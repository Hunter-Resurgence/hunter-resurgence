// Server admin API, on localhost only (Swagger UI: http://localhost/swagger): the player's wallet and inventory,
// grants of items and currency, item definitions and the latest misses. Errors are RFC 7807 problem details.
using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Resurgence.Server;

public static class AdminApi
{
    public static void MapAdmin(this WebApplication app, Replay.Game game, string? workDir, string[] hosts)
    {
        var admin = app.MapGroup("/admin").RequireHost(hosts).WithGroupName("admin").WithTags("Admin");
        var state = game.State;
        var log = app.Services.GetRequiredService<RequestLog>();
        var reports = app.Services.GetService<ProblemReports>();
        if (app.Services.GetService<News>() is { } news) admin.MapNewsAdmin(news, () => game.Cfg);

        admin.MapGet("/player-ref", Results<Ok<PlayerRef>, ProblemHttpResult> ([Description("The account's value in the anti-cheat service's calls")] string? hash, [Description("User id")] long? account,
                                                                              [Description("Handle")] string? handle, [Description("A hunt's id: its account, and the hunt's value")] long? hunt) =>
            {
                if (state is null)
                    return NoState();
                if (new object?[] { hash, account, handle, hunt }.Count(v => v is not null) != 1)
                    return TypedResults.Problem("give exactly one of hash, account, handle, hunt", statusCode: 400, title: "One parameter");
                return PlayerRef.Find(state.Store, hash, account, handle, hunt) is { } found ? TypedResults.Ok(found)
                    : TypedResults.Problem("no account for it", statusCode: 404, title: "Unknown account");
            })
             .WithName("GetPlayerRef").WithSummary("Which account a value of the anti-cheat service's calls is, and back")
             .WithDescription("`{ref, account, handle}`, with `hunt` (the hunt's value) when `hunt` was asked. `ref` is null for an account without a Steam id. Works in every `attestation` mode and calls nothing.")
             .ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);

        admin.MapGet("/brought-harvests", Results<Ok<BroughtHarvest[]>, ProblemHttpResult> ([Description("The bringer's value in the anti-cheat service's calls")] string? player) =>
            {
                if (state is null)
                    return NoState();
                if (string.IsNullOrEmpty(player))
                    return TypedResults.Problem("player is required", statusCode: 400, title: "Bad request");
                using var con = state.Store.Open();
                return TypedResults.Ok(Decisions.List(con, player));
            })
             .WithName("GetBroughtHarvests").WithSummary("The harvests one player's game brought to others")
             .WithDescription("`[{account, handle, kill, ts, hunt, marked, hidden, decidedAt}]`, newest first: the shooter and his kill, the value of the bringer's hunt, whether that hunt is shadowed and whether the kill is left off the boards. Works in every `attestation` mode and calls nothing.")
             .ProducesProblem(400).ProducesProblem(503);

        // a picture command of the command line, run here where the pictures' locks cover it (#1863); offline servers have no uploads or claims of their own, so they are made once
        var uploads = app.Services.GetService<Uploads>();
        var claims = app.Services.GetService<Claims>();
        admin.MapPost("/commands", (CommandRelay.Request request) =>
                CommandRelay.Serve(request, state is null || workDir is null ? null : new PictureCommand.Context(state,
                    () => uploads ??= new Uploads(state, workDir) { Pictures = PictureLinks.FromCfg(game.Cfg) },
                    () => claims ??= new Claims(state, new Archive((string?)game.Cfg["archive_db"] ?? Path.Combine(workDir, "archive.db")), workDir) { Pictures = PictureLinks.FromCfg(game.Cfg) },
                    game.Cfg, workDir, TextWriter.Null, TextWriter.Null), app.Lifetime.ApplicationStopping))
             .ExcludeFromDescription();

        admin.MapGet("/status", () => TypedResults.Ok(new Status(
                state is null || workDir is null ? null : Path.Combine(workDir, "state.db"),
                game.Cfg["install_dir"] is JsonValue dir ? ArcList.ArchiveIndex((string)dir!).Count : 0,
                log.Misses().Length)))
             .WithName("GetStatus").WithSummary("What the server serves from");

        admin.MapGet("/closed-value", Results<Ok<ClosedValueStatus>, ProblemHttpResult> () =>
            {
                if (state is null) return NoState();
                var held = state.ClosedValue.Current;  // read once: the size and the hash are of one value
                return TypedResults.Ok(new ClosedValueStatus(state.ClosedValue.Source is not null, held?.Bytes, held?.Sha256, ClosedCounts.NoValueDays(state.Store)));
            })
             .WithName("GetClosedValue").WithSummary("The size and SHA-256 of the value for the closed part the server holds").ProducesProblem(503);

        admin.MapGet("/wallet", Results<Ok<Dictionary<string, double>>, ProblemHttpResult> ([Description(AccountDoc)] string? account) =>
                state is null ? NoState() : ResolveAccount(state, account) is not { } id ? NoAccount(account!)
                : TypedResults.Ok(state.Wallet(id).ToDictionary(kv => kv.Key, kv => Py.D(kv.Value))))
             .WithName("GetWallet").WithSummary("Balance per currency (em, gm)").ProducesProblem(503);

        admin.MapGet("/inventory", Results<Ok<JsonArray>, ProblemHttpResult> ([Description(AccountDoc)] string? account) =>
                state is null ? NoState() : ResolveAccount(state, account) is not { } id ? NoAccount(account!)
                : TypedResults.Ok(state.Inventory(id)))
             .WithName("GetInventory").WithSummary("Owned items: item_id, slot (0 = stash), guid, metadata, units").ProducesProblem(503);

        admin.MapGet("/items/{itemId:long}", Results<Ok<JsonObject>, ProblemHttpResult> (long itemId) =>
                state is null ? NoState()
                : state.ItemInfo(itemId) is { } info ? TypedResults.Ok(info)
                : TypedResults.Problem($"item {itemId} has no definition", statusCode: 404, title: "Unknown item"))
             .WithName("GetItem").WithSummary("Item definition as heartbeat update 10 sends it").ProducesProblem(404).ProducesProblem(503);

        admin.MapPost("/grants/items", Results<Ok<ItemGrantResult>, ValidationProblem, ProblemHttpResult> (ItemGrant grant, [Description(AccountDoc)] string? account) =>
            {
                var errors = new Dictionary<string, string[]>();
                if (grant.ItemId is null) errors["itemId"] = ["required"];
                if (grant.Count is < 1 or > MaxStacks) errors["count"] = [$"1 to {MaxStacks}"];
                if (errors.Count > 0)
                    return TypedResults.ValidationProblem(errors);
                if (state is null)
                    return NoState();
                if (ResolveAccount(state, account) is not { } id)
                    return NoAccount(account!);
                var itemId = grant.ItemId!.Value;
                if (!state.GrantItems(id, itemId, grant.Count))
                    return state.ItemInfo(itemId) is null
                        ? TypedResults.Problem($"item {itemId} has no definition", statusCode: 404, title: "Unknown item")
                        : TypedResults.Problem($"the account would own more of item {itemId} than its limit", statusCode: 409, title: "Own limit");
                return TypedResults.Ok(new ItemGrantResult(itemId, grant.Count, Py.Str(state.ItemInfo(itemId)!["name"])));
            })
             .WithName("GrantItems").WithSummary("Give the player items")
             .WithDescription("Full stacks in slot 0. A running hunt gets them with its next heartbeat (update 10), else the "
                              + "next connect. Not idempotent: every call grants again. Refused (409, nothing granted) when the account would own more of the item than its limit "
                              + "(docs/server.md#ownership-limits).")
             .ProducesProblem(404).ProducesProblem(409).ProducesProblem(503);

        admin.MapPost("/grants/currency", Results<Ok<Balance>, ValidationProblem, ProblemHttpResult> (CurrencyGrant grant, [Description(AccountDoc)] string? account) =>
            {
                var errors = new Dictionary<string, string[]>();
                if (grant.Currency is not ("em" or "gm")) errors["currency"] = ["em or gm"];
                if (grant.Amount is null) errors["amount"] = ["required"];
                else if (!ValidAmount(grant.Amount.Value)) errors["amount"] = [$"a number from -{MaxAmount} to {MaxAmount}"];
                if (errors.Count > 0)
                    return TypedResults.ValidationProblem(errors);
                if (state is null)
                    return NoState();
                if (ResolveAccount(state, account) is not { } id)
                    return NoAccount(account!);
                return state.Give(id, grant.Currency!, grant.Amount!.Value) is { } balance
                    ? TypedResults.Ok(new Balance(grant.Currency!, Py.D(balance)))
                    : TypedResults.Problem($"{grant.Currency} unchanged: the balance would drop below 0", statusCode: 409, title: "Insufficient balance");
            })
             .WithName("GrantCurrency").WithSummary("Add to (or, negative, take from) a balance")
             .WithDescription("Sent as update 15 with the next heartbeat, else carried by the next connect. Not idempotent.")
             .ProducesProblem(409).ProducesProblem(503);

        admin.MapPost("/rescore", Results<Ok<RescoreResult[]>, ProblemHttpResult> ([Description("User id or handle; omitted: every account")] string? account,
                                                                               [Description("true (default): report only, write nothing")] bool? dry_run,
                                                                               [Description("Kill id of that account: that harvest alone")] long? kill) =>
            {
                if (state is null)
                    return NoState();
                if (kill is not null && string.IsNullOrWhiteSpace(account))
                    return TypedResults.Problem("kill ids are per account: give the account too", statusCode: 400, title: "Account missing");
                long? only = null;
                if (!string.IsNullOrWhiteSpace(account))
                {
                    if (ResolveAccount(state, account) is not { } id)
                        return NoAccount(account);
                    only = id;
                }
                return TypedResults.Ok(state.Rescore(only, dry_run ?? true, kill).Select(r => new RescoreResult(r.Account, r.Rescored, r.Paid, r.Gms, r.Harvests)).ToArray());
            })
             .WithName("Rescore").WithSummary("Score stored harvests again and pay the gm$ they missed")
             .WithDescription("Each stored harvest is scored with today's rules. A changed score updates the harvest page; round(css) gm$ is paid "
                              + "once per kill (never when a `CSS Reward (Animal Id: <kill>)` wallet row exists) and a reward already paid is not taken back. "
                              + "A harvest that now scores nothing gets 0. Disqualified harvests stay as they are. Repeating pays nothing more. "
                              + "`harvests` lists each changed harvest with its old and new score and the gm$ its kill was paid, and the stored `context` of the kill. A harvest with `huntStored` true (its hunt has no event decision, so it was judged by the hunt its context stored) is report-only: listed, also when only a payment is missing, never updated or paid, and in no count. dry_run (default true) reports without writing; a real run drops the kept boards. kill (with account) rescores that harvest alone.")
             .ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);

        // Nothing starts a season by itself: the operator calls this on the dates of the rhythm below, which the original has used since 2023.
        admin.MapPost("/season/start", Results<Ok<Store.Season>, ProblemHttpResult> () =>
                state is null ? NoState()
                : state.Store.StartSeason((long)state.Clock()) is { } season ? TypedResults.Ok(season)
                : TypedResults.Problem("the current season started this second or later", statusCode: 409, title: "Season too young"))
             .WithName("StartSeason").WithSummary("Close the current leaderboard season and start the next")
             .WithDescription("The current season ends one second before now and the next number starts now (`{no, start, end}` of the new one, `end` null); harvests made from now on rank in it. Proposed rhythm: the first day of March, June, September and December. "
                              + "The Hall of Fame of the ended season is then available. 409 when the current season started this second or later.")
             .ProducesProblem(409).ProducesProblem(503);

        admin.MapGet("/taxidermies", Results<Ok<JsonArray>, ProblemHttpResult> ([Description(AccountDoc)] string? account) =>
                state is null ? NoState() : ResolveAccount(state, account) is not { } id ? NoAccount(account!) : TypedResults.Ok(state.Taxidermies(id)))
             .WithName("GetTaxidermies").WithSummary("The account's taxidermized harvests, newest first")
             .WithDescription("`[{kill, species, harvested, done: taxidermy|skull, currency: em|gm, paid, ts}]`; `currency`, `paid` and `ts` (Unix seconds) are null for a harvest the game marked taxidermized before the price existed.")
             .ProducesProblem(404).ProducesProblem(503);

        admin.MapPost("/taxidermies/{kill:long}/undo", Results<Ok<TaxidermyUndone>, ProblemHttpResult> (long kill, [Description(AccountDoc)] string? account, [Description("true (default): give the price back")] bool? refund) =>
            {
                if (state is null)
                    return NoState();
                if (ResolveAccount(state, account) is not { } id)
                    return NoAccount(account!);
                return state.UndoTaxidermy(id, kill, refund ?? true) is { } undone
                    ? TypedResults.Ok(new TaxidermyUndone(kill, undone.Currency, undone.Amount))
                    : TypedResults.Problem($"harvest {kill} is not taxidermized", statusCode: 404, title: "Not taxidermized");
            })
             .WithName("UndoTaxidermy").WithSummary("Take a taxidermy back")
             .WithDescription("The harvest is no longer taxidermized (nor a skull), so it leaves the lodge editor's trophy list and can be bought again within its window; the price is given back with a wallet row "
                              + "(`refund` false keeps it). Nothing happens to a lodge slot that held it.")
             .ProducesProblem(404).ProducesProblem(503);

        admin.MapPost("/spawn", Results<Ok<Spawner.Entry>, ValidationProblem, ProblemHttpResult> (Spawner.Request req) =>
            {
                var errors = Spawner.Validate(req);
                if (errors.Count > 0)
                    return TypedResults.ValidationProblem(errors);
                return state is null ? NoState() : TypedResults.Ok(state.Spawns.Add(req));
            })
             .WithName("AddSpawn").WithSummary("Add animals to the next hunt")
             .WithDescription("A group of one species appended to the `populations` row of that reserve (a new row when the reserve "
                              + "has none) in the next connect reply, so it needs a new hunt. x/z default to the expedition start. "
                              + "minWeight/maxWeight (integer kg, both > 0) fix weight = trophy value. dormant: the group exists "
                              + "but sleeps until /admin/spawn/wake; use it for solo hunts (a guest of a multiplayer game never sees a group that slept "
                              + "at the start). Stored in the spawn file.")
             .ProducesProblem(503);

        admin.MapGet("/spawn", Results<Ok<SpawnList>, ProblemHttpResult> ([Description(AccountDoc)] string? account) => state is null
                ? NoState()
                : ResolveAccount(state, account) is not { } id ? NoAccount(account!)
                : TypedResults.Ok(new SpawnList(state.Spawns.List(), state.Spawns.AppliedOf(state.WakeTarget(id)))))
             .WithName("GetSpawns").WithSummary("Spawn entries and where the account's last connect put them (population id, group index)")
             .WithDescription("In a multiplayer game the host's: the hunt the account's game runs.")
             .ProducesProblem(503);

        admin.MapDelete("/spawn", Results<Ok<SpawnRemoved>, ProblemHttpResult> ([Description("Entry id; omitted: all")] int? id) =>
                state is null ? NoState() : TypedResults.Ok(new SpawnRemoved(state.Spawns.Remove(id))))
             .WithName("DeleteSpawns").WithSummary("Remove one spawn entry or all").ProducesProblem(503);

        admin.MapPost("/spawn/wake", Results<Ok, ValidationProblem, ProblemHttpResult> (SpawnWake wake, [Description(AccountDoc)] string? account) =>
            {
                var errors = new Dictionary<string, string[]>();
                if (wake.PopulationId is null or < 0) errors["populationId"] = ["required, from GET /admin/spawn"];
                if (wake.Group is null) errors["group"] = ["required, from GET /admin/spawn"];
                if (errors.Count > 0)
                    return TypedResults.ValidationProblem(errors);
                if (state is null)
                    return NoState();
                if (ResolveAccount(state, account) is not { } id)
                    return NoAccount(account!);
                var host = state.WakeTarget(id);
                if (!state.Spawns.AppliedOf(host).Any(a => a.PopulationId == wake.PopulationId && a.Group == wake.Group))
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["group"] = ["not one the account's last connect put there: take populationId and group from GET /admin/spawn"] });
                state.WakeGroup(host, wake.PopulationId!.Value, wake.Group!.Value);
                return TypedResults.Ok();
            })
             .WithName("WakeSpawn").WithSummary("Wake a dormant group in the running hunt")
             .WithDescription("Heartbeat update 5 with the next heartbeat: the client activates the group once. It fixes when, "
                              + "not where; a group that is already active ignores it. Only a pair GET /admin/spawn lists is accepted. In a multiplayer "
                              + "game it goes to the host.")
             .ProducesProblem(503);

        admin.MapGet("/misses", Ok<JsonObject[]> ([Description("How many, newest first (1–1000, default 50)")] int? limit) =>
                TypedResults.Ok(log.Misses().Reverse().Take(Math.Clamp(limit ?? 50, 1, 1000))
                    .Select(l => JsonNode.Parse(l)!.AsObject()).ToArray()))
             .WithName("GetMisses").WithSummary("Requests nothing could answer (the miss log: keys only)");

        admin.MapGet("/reports", Results<Ok<List<ProblemReports.Item>>, ProblemHttpResult> () =>
                reports is null ? NoReports() : TypedResults.Ok(reports.List()))
             .WithName("GetReports").WithSummary("The problem reports the launcher sent (kept 30 days), newest first")
             .WithDescription("Each `{reference, account, handle, ts, trigger, size}`. Download one with `GET /admin/reports/<reference>`.").ProducesProblem(503);

        admin.MapGet("/reports/{reference}", Results<FileContentHttpResult, ProblemHttpResult> (string reference) =>
                reports is null ? NoReports()
                : reports.PathOf(reference) is not { } zip ? TypedResults.Problem($"no report {reference}", statusCode: 404, title: "Unknown report")
                : TypedResults.File(File.ReadAllBytes(zip), "application/zip", reference + ".zip"))
             .WithName("GetReport").WithSummary("Download a problem report's zip by its reference (p<account>-<8 hex>)").ProducesProblem(404).ProducesProblem(503);

        admin.MapGet("/diagnostics", Results<Ok<Diagnostics>, ProblemHttpResult> ([Description(AccountDoc)] string? account) =>
                state is null ? NoState() : ResolveAccount(state, account) is not { } id ? NoAccount(account!)
                : TypedResults.Ok(Diagnostics.Of(state.Store, id, Store.Now())))
             .WithName("GetDiagnostics").WithSummary("The account's last 30 days: crash reports, hunts without a disconnect, hunts under 60 s, event 30 count; the networks of its hunts of the last 14 days")
             .WithDescription("`crashes`: the kept crash and error reports (time, kind, module, frames with the crashing one first, message); `noDisconnect`: hunts that ended without the game's disconnect call; "
                              + "`short`: closed hunts under 60 s (both newest first, at most 100); `event30`: how many times the game said the connection to the host failed; `networks`: the hunts of the last 14 days by `country`, `asn` and `ip` (null: not known, or the address cleared), with their count and the latest start; "
                              + "`addresses`: the addresses the account used at a sign-in, a launch, a connect or a signed-in request, newest first, each with `first` and `last` seen (docs/server.md#network-logs).").ProducesProblem(404).ProducesProblem(503);

        admin.MapGet("/hunting", Results<Ok<JsonObject>, ProblemHttpResult> () => state is null ? NoState() : TypedResults.Ok(state.HuntingAdmin()))
             .WithName("GetHuntingStatistics").WithSummary("Every player's server playtime and hunting figures, with names")
             .WithDescription("`{since, events: [{name, kind, start, end, multiplier}], players: [{account, handle, huntSecondsHere, reserves: [{reserve, gm, baseGm, harvests, hours, gmPerHour, gmPerHarvest, harvestsPerHour, comparableGmPerHour, comparableGmPerHarvest}], species: [{species, reserve, harvests, gm, baseGm}], otherGm: {mission, community, daily, dog}}]}`, "
                              + "`baseGm` and the `comparable` rates are the gm$ without any bonus (`wallet_log.base`); `events` are the events overlapping the period, whose bonuses a paid figure includes. "
                              + "most playtime first: the hunts since `playtime_since`, the gm$ of the harvests (`CSS Reward` wallet rows) on the hunts' reserves and, apart, the mission, community, daily and dog rewards since then. No 5-player floor. "
                              + "Computed on demand and kept an hour, like `GET /stats/hunting`.").ProducesProblem(503);

        admin.MapGet("/hunting/daily", Results<Ok<StatsDaily>, ProblemHttpResult> ([Description("First day, yyyy-MM-dd; default 29 days before `to`")] string? from, [Description("Last day, yyyy-MM-dd; default today (UTC)")] string? to,
                                                                                   [Description("Reserve id")] string? reserve, [Description("Species id")] string? species) =>
                state is null ? NoState()
                : StatsQuery.Parse(from, to, reserve, species, out var problem) is { } query ? TypedResults.Ok(state.HuntingDays(query, operatorView: true))
                : TypedResults.Problem(problem, statusCode: 400, title: "Bad request"))
             .WithName("GetHuntingDays").WithSummary("The hunting statistics per UTC day, without the 5-player floor")
             .WithDescription("The answer of `GET /stats/hunting/daily` with every day's figures, however few hunters it has.").ProducesProblem(400).ProducesProblem(503);

        admin.MapPost("/ban", async Task<Results<Ok<BanResult>, ProblemHttpResult>> ([Description("User id or handle of the account, or a Steam id (17 digits)")] string? who, [Description("Why; kept with the ban, at most 200 characters")] string? reason,
                                                                                    [Description("true: also ban every address the account used in the stored window (an IPv6 address as its /64), as `POST /admin/ban-ip` does")] bool? withIps) =>
            {
                if (state is null) return NoState();
                var (done, status, error) = await BanAsync(state, who ?? "", reason, withIps ?? false);
                return done is { } ban ? TypedResults.Ok(ban) : TypedResults.Problem(error, statusCode: status, title: status == 404 ? "Unknown account" : "No Steam id");
            })
             .WithName("BanSteamId").WithSummary("Ban a Steam id and its current account")
             .WithDescription("The Steam id can sign in no more, deleting the account does not lift the ban, and `banned` is set on its current account (its tokens stop working, public reads skip it). "
                              + "`who` is an account (user id or handle) or a Steam id itself, 17 digits. Repeating replaces the reason. `{steam, account}`; 404 for an account that does not exist, 409 for one without a Steam id. "
                              + "With `withIps` the reply also has `addresses`: `{banned: [{range, mirrored}], skipped: [why]}`, the ranges banned and the addresses of the account that may not be banned.")
             .ProducesProblem(404).ProducesProblem(409).ProducesProblem(503);

        admin.MapPost("/ban-ip", async Task<Results<Ok<IpBanResult>, ProblemHttpResult>> ([Description("An IP address or a range (`address/prefix`)")] string? target, [Description("Why; kept with the ban, at most 200 characters")] string? reason) =>
            {
                if (state is null) return NoState();
                var (done, error) = await state.Ips.BanAsync(target ?? "", reason ?? "");
                return done is { } ban ? TypedResults.Ok(ban) : TypedResults.Problem(error, statusCode: 400, title: "Not banned");
            })
             .WithName("BanIp").WithSummary("Ban an IP address or a range")
             .WithDescription("An IPv4 address bans that address, an IPv6 address its /64, a range exactly that range. Sign-in, Start game and every request of the game with a token from it are refused as a banned Steam id's are, and a signed-in website request from it is signed out. "
                              + "The ban is also made a Cloudflare IP Access Rule (settings `cloudflare_api_token` and `cloudflare_zone_id`); the server makes the rule itself and the reply waits for it: `mirrored` is false when the settings are unset, or with `pending` true when Cloudflare refused (`error` says why; the server tries again within a minute, `POST /admin/ban-ip/sync` at once). "
                              + "Repeating replaces the reason. 400 for something that is not an address or range, and for a range with a private, loopback, link-local or shared address or a `trusted_proxies` entry in it.")
             .ProducesProblem(400).ProducesProblem(503);

        admin.MapPost("/unban-ip", async Task<Results<Ok<IpUnbanResult>, ProblemHttpResult>> ([Description("The address or range as it was banned")] string? target) =>
            {
                if (state is null) return NoState();
                var (done, pending, error) = await state.Ips.UnbanAsync(target ?? "");
                return done ? TypedResults.Ok(new IpUnbanResult(IpRange.Parse(target)!.Value.ToString(), pending)) : TypedResults.Problem(error, statusCode: error!.EndsWith("banned") ? 404 : 400, title: "Not lifted");
            })
             .WithName("UnbanIp").WithSummary("Lift the ban of an IP address or a range")
             .WithDescription("`{range, pending}`: `pending` is true when its Cloudflare rule could not be removed (logged; `POST /admin/ban-ip/sync` removes it). 400 for something that is not an address or range, 404 for one that is not banned.")
             .ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);

        admin.MapGet("/ban-ip", Results<Ok<List<IpBanRow>>, ProblemHttpResult> () => state is null ? NoState() : TypedResults.Ok(state.Ips.List()))
             .WithName("GetIpBans").WithSummary("The banned IP addresses and ranges, newest first")
             .WithDescription("Each `{range, ts, reason, mirrored, lifted, accounts, pending, error}`: `mirrored` is whether Cloudflare has the rule, `lifted` a lifted ban whose rule is still at Cloudflare, `pending` that the server has still to settle the row with Cloudflare, `error` (when there is one) what its last try failed with, `accounts` the accounts with a stored address in the range.").ProducesProblem(503);

        admin.MapGet("/ban-ip/preview", Results<Ok<IpBanPreview>, ProblemHttpResult> ([Description("An IP address or a range (`address/prefix`)")] string? target) =>
            {
                if (state is null) return NoState();
                var (done, error) = state.Ips.Preview(target ?? "");
                return done is { } preview ? TypedResults.Ok(preview) : TypedResults.Problem(error, statusCode: 400, title: "Not a range");
            })
             .WithName("PreviewIpBan").WithSummary("What a ban of an IP address or range would reach, before it is made")
             .WithDescription("Writes nothing. `{range, accounts, refusal?}`: the range as `POST /admin/ban-ip` would ban it, the accounts with a stored address in it (`account_ips` and the hunts' addresses, an IPv6 address as its /64) and, when the ban would be refused, why. 400 for something that is not an address or range.")
             .ProducesProblem(400).ProducesProblem(503);

        admin.MapPost("/ban-ip/sync", async Task<Results<Ok<IpSyncResult>, ProblemHttpResult>> () =>
            {
                if (state is null) return NoState();
                try
                {
                    var (created, removed, failed) = await state.Ips.SyncAsync();
                    return TypedResults.Ok(new IpSyncResult(created, removed, failed));
                }
                catch (InvalidOperationException e)
                {
                    return TypedResults.Problem(e.Message, statusCode: 409, title: "No Cloudflare settings");
                }
            })
             .WithName("SyncIpBans").WithSummary("Make Cloudflare's IP Access Rules match the bans")
             .WithDescription("The server's pass over the whole zone now: creates the rule of every ban that has none, removes the rules of lifted bans and every rule of ours that no ban names: `{created, removed, failed}` (a failure is logged, kept on the ban's row and tried again within a minute). 409 without `cloudflare_api_token` and `cloudflare_zone_id`.")
             .ProducesProblem(409).ProducesProblem(503);

        admin.MapPost("/session-rules/reset", Results<Ok<string[]>, ProblemHttpResult> () =>
            {
                if (state is null) return NoState();
                var tripped = state.Guard.Tripped();
                state.Guard.Reset();
                return TypedResults.Ok(tripped.ToArray());
            })
             .WithName("ResetSessionRules").WithSummary("Clear the circuit breakers of the session rules")
             .WithDescription("A session rule (`web_cookie_outside`, `session_rule_a`, `session_rule_c`, `session_rule_d`) that fired for more than 5 different accounts within an hour only alerts from then on (docs/server/sign-in.md#session-guard). This lets every rule act by its setting again. The reply lists the rules that had tripped.")
             .ProducesProblem(503);

        admin.MapPost("/unban", Results<Ok<BanResult>, ProblemHttpResult> ([Description("The Steam id, 17 digits")] string? steam) =>
            {
                if (state is null) return NoState();
                var (done, status, error) = Unban(state, steam ?? "");
                return done is { } lifted ? TypedResults.Ok(lifted) : TypedResults.Problem(error, statusCode: status, title: status == 400 ? "Not a Steam id" : "Not banned");
            })
             .WithName("UnbanSteamId").WithSummary("Lift the ban of a Steam id and of its current account")
             .WithDescription("`{steam, account}`, with `pcStillBanned` when a PC ban of it stands; 400 for a value that is not 17 digits, 404 for a Steam id that is not banned. The ban stays on record with its lift time: the review list says the id was banned before.")
             .ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);

        admin.MapPost("/lock", Results<Ok<Locks.LockResult>, ProblemHttpResult> ([Description("User id or handle of the account, or a Steam id (17 digits)")] string? who, [Description("Why; kept with the lock, at most 200 characters")] string? reason) =>
            {
                if (state is null) return NoState();
                var (done, status, error) = Locks.LockAccount(state, who ?? "", reason);
                return done is { } locked ? TypedResults.Ok(locked) : TypedResults.Problem(error, statusCode: status, title: status == 404 ? "Unknown account" : "No Steam id");
            })
             .WithName("LockAccount").WithSummary("Lock an account: its owner cannot sign in or play, and nobody else sees it")
             .WithDescription("The Steam id is locked (docs/server.md#account-locks) and so is its current account: its web sessions and game tokens are deleted now, sign-in, the app exchange, `/auth/me`, Start game and the game refuse it, and every other player's read finds it as a handle that does not exist. "
                              + "Nothing of the account is deleted. Kept by Steam id: a new account of it is locked too, and deleting the account does not lift it. `who` is an account (user id or handle) or a Steam id itself, 17 digits. Repeating replaces the reason. "
                              + "`{steam, account}`; 404 for an account that does not exist, 409 for one without a Steam id.")
             .ProducesProblem(404).ProducesProblem(409).ProducesProblem(503);

        admin.MapPost("/unlock", Results<Ok<Locks.LockResult>, ProblemHttpResult> ([Description("User id or handle of the account, or a Steam id (17 digits)")] string? who) =>
            {
                if (state is null) return NoState();
                var (done, status, error, notLocked) = Locks.UnlockAccount(state, who ?? "");
                return done is { } unlocked ? TypedResults.Ok(unlocked) : TypedResults.Problem(error, statusCode: status, title: status == 409 ? "No Steam id" : notLocked ? "Not locked" : "Unknown account");
            })
             .WithName("UnlockAccount").WithSummary("Lift the lock of an account")
             .WithDescription("Everything of the account is shown and works again; its sessions are not given back (the player signs in again), and what was skipped while it was locked is not paid by itself (`admin referral pay-qualified --apply`, `admin referral pay-welcome --apply`, `admin bounty pay`). `{steam, account}`; 404 for an account that does not exist or a Steam id that is not locked, 409 for an account without a Steam id.")
             .ProducesProblem(404).ProducesProblem(409).ProducesProblem(503);

        admin.MapGet("/lock", Results<Ok<List<Locks.LockRow>>, ProblemHttpResult> () => state is null ? NoState() : TypedResults.Ok(state.Store.LockRows()))
             .WithName("GetLocks").WithSummary("The locked accounts, oldest first")
             .WithDescription("Each `{steam, account, handle, ts, reason}`: `account` and `handle` are the Steam id's account now, null when it has none.").ProducesProblem(503);

        admin.MapPost("/accounts/{account}/message", Results<Ok<MessageSent>, ProblemHttpResult> ([Description("User id or handle of the account")] string account, MessageText body) =>
                Message(state, account, body.Text))
             .WithName("MessageAccount").WithSummary("Write one player an inbox message from the server")
             .WithDescription("Body `{text}`: plain text, at most 2000 characters, kept as written. The player finds it as an unread message of the server's notice thread, the one a review decision writes (the game's inbox, the launcher's and the website's messages); "
                              + "it is logged for `admin messages --sent`. `{sent: 1}`; 400 for an empty or too long text, 404 for an account that does not exist.")
             .ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);

        admin.MapPost("/message", Results<Ok<MessageSent>, ProblemHttpResult> (MessageText body) => Message(state, null, body.Text))
             .WithName("MessageAll").WithSummary("Write every player an inbox message from the server")
             .WithDescription("As `POST /admin/accounts/{account}/message`, to every account: an announcement. `{sent}` is the number of accounts that got it. There is no confirmation here: the command line asks for one.")
             .ProducesProblem(400).ProducesProblem(503);

        admin.MapPost("/accounts/{account}/rename", Results<Ok<RenameResult>, ProblemHttpResult> ([Description("User id or handle of the account")] string account, [Description("The new handle, checked as a sign-up checks it")] string? handle,
                                                                                                  [Description("true: write; default false: a dry run")] bool? apply) =>
            {
                if (state is null) return NoState();
                var (done, status, error) = Rename(state, account, handle ?? "", apply ?? false);
                return done is { } renamed ? TypedResults.Ok(renamed) : TypedResults.Problem(error, statusCode: status, title: status switch { 400 => "Bad handle", 404 => "Unknown account", _ => "Handle not free" });
            })
             .WithName("RenameAccount").WithSummary("Give an account a new handle")
             .WithDescription("Dry run unless `apply` is true: `{account, old, new, applied}`. The new handle must be valid as at sign-up (3 to 30 letters, digits, - or _, starting with a letter or a digit), free in any case and not reserved "
                              + "(another player left it less than `rename_cooldown_days` days ago); the operator's rename ignores the cooldown between a player's own renames and does not start it. `accounts.handle` and the handle in the account's stored profile change in one transaction, "
                              + "so its public pages answer under the new handle at once; the old one is reserved for the account and a `handle_history` row says who renamed it. 400 for a handle that is not valid, 404 for an account that does not exist, "
                              + "409 for a handle another account has or has reserved, or the account's own.")
             .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503);

        admin.MapPost("/accounts/{account}/revoke", Results<JsonHttpResult<Claims.Revocation>, ProblemHttpResult> ([Description("User id or handle of the account")] string account, [Description("true: delete the account too, at once")] bool? delete,
                                                                                                                   [Description("true: revoke although the account has played since its earliest restore or has a claim over a backup of its own")] bool? force, [Description("true: write; default false: a dry run")] bool? apply,
                                                                                                                   [Description("Why; the player gets it in the inbox, at most 500 characters")] string? reason) =>
            {
                if (state is null) return NoState();
                if (app.Services.GetService<Claims>() is not { } claims || app.Services.GetService<Uploads>() is not { } uploads)
                    return TypedResults.Problem("revoking a restore needs a community server (offline_mode false)", statusCode: 503, title: "Claims off");
                if (ResolveAccount(state, account) is not { } id || string.IsNullOrWhiteSpace(account)) return NoAccount(account);
                if (reason is { Length: > MaxReason }) return TypedResults.Problem($"the reason is {reason.Length} characters: at most {MaxReason}", statusCode: 400, title: "Bad reason");
                var done = claims.Revoke(id, delete ?? false, force ?? false, apply ?? false, reason, uploads);
                return TypedResults.Json(done, statusCode: done.Status);
            })
             .WithName("RevokeRestore").WithSummary("Undo a wrong restore of an archive claim or a backup zip")
             .WithDescription("Dry run unless `apply` is true: `{status, applied, message, counts}` with what the revoke removes and what the account did since the restore (see docs/server.md#archive-claims). "
                              + "Without `delete` the account is back to the starting profile, its restored user ids and the archived profile are free again, its claim row is `revoked` with the reason and the player gets the reason in the inbox. "
                              + "With `delete` the account is deleted at once (its Steam id waits 24 hours before it can claim), also one whose own delete is under way. 409 (nothing written): no restore to revoke, the account has played since its earliest restore or has a claim over a backup of its own and `force` is not true, "
                              + "the restored backup gave the account its user id (delete it), or, without `delete`, the account is being deleted; 500 (the account stays): the evidence archive of a held or banned account could not be written, or a picture of the account could not be deleted (some may be gone already), see docs/server/restore.md#what-a-delete-keeps; 404 for an account that does not exist; 503 without claims. Boards read the `bests` table, which the same transaction makes again.")
             .ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);
    }

    public const int MaxStacks = 1000;  // one transaction per grant
    const long MaxAmount = 1L << 53;  // larger doubles skip whole numbers; NaN or Infinity would reach the client's JSON

    public static bool ValidAmount(double amount) => Math.Abs(amount) <= MaxAmount;

    const string AccountDoc = "User id or handle of the account; omitted: the local account";

    /// <summary>The account an operator names (user id or handle); no name: the local account; null: no such account.</summary>
    public static long? ResolveAccount(State state, string? who) =>
        string.IsNullOrWhiteSpace(who) ? state.LocalAccount
        : long.TryParse(who, out var id) && state.Store.AccountExists(id) ? id
        : state.Store.AccountByHandle(who);

    /// <summary>The account an operator names for `admin signout`: a user id, a handle or a Steam id (17 digits).</summary>
    public static long? ResolveAccountOrSteam(State state, string who) => IsSteamId(who.Trim()) ? state.Store.AccountBySteam(who.Trim()) : ResolveAccount(state, who.Trim());

    /// <summary>A Steam id is 17 digits.</summary>
    public static bool IsSteamId(string s) => s.Length == 17 && s.All(char.IsAsciiDigit);

    /// <summary>`admin ban`: the Steam id of the account an operator names (user id or handle), or the Steam id itself (17 digits; an account of it may not exist), banned with a reason (at most 200 characters)
    /// and `banned` set on its current account. A ban of an account that has no Steam id is refused: there is nothing to keep out of a new sign-in.
    /// Status and Error say why Done is null: 404 unknown, 409 no Steam id.</summary>
    public static (BanResult? Done, int Status, string? Error) Ban(State state, string who, string? reason)
    {
        who = who.Trim();
        string? steam;
        if (IsSteamId(who)) steam = who;
        else if (who != "" && ResolveAccount(state, who) is { } id)
        {
            if (state.Store.SteamId64(id) is not { } own) return (null, 409, $"account {who} has no Steam id: nothing to ban");
            steam = own;
        }
        else return (null, 404, $"no account {who}");
        var (account, holds) = state.Store.Ban(steam, Reason(reason), (long)state.Clock(), state.OldProfiles);
        return (new BanResult(steam, account, Held: Any(holds?.Held), AlreadyHeld: Any(holds?.AlreadyHeld), NameOnly: Any(holds?.NameOnly), HoldError: holds?.Error), 200, null);

        static List<Holds.Profile>? Any(List<Holds.Profile>? list) => list is { Count: > 0 } ? list : null;
    }

    /// <summary>A ban's reason as it is stored: trimmed, at most 200 characters.</summary>
    internal static string Reason(string? reason) => (reason ?? "").Trim() is var why && why.Length > 200 ? why[..200] : why;

    /// <summary><see cref="Ban"/> and, with <paramref name="withIps"/>, the ban of every address of the account it banned (<see cref="IpBans.BanAccountAsync"/>); a Steam id with no account (deleted) is reached through the Steam id its kept rows carry.</summary>
    public static async Task<(BanResult? Done, int Status, string? Error)> BanAsync(State state, string who, string? reason, bool withIps)
    {
        var (done, status, error) = Ban(state, who, reason);
        if (done is not null && withIps)
            done = done with { Addresses = await state.Ips.BanAccountAsync(done.Account, done.Steam, (reason ?? "").Trim()) };
        return (done, status, error);
    }

    /// <summary>`admin unban`: lifts the ban of a Steam id (17 digits) and of its current account. Status 400: not a Steam id, 404: it was not banned.</summary>
    public static (BanResult? Done, int Status, string? Error) Unban(State state, string steam)
    {
        steam = steam.Trim();
        if (!IsSteamId(steam)) return (null, 400, "a Steam id is 17 digits");
        var (lifted, released, holdError) = state.Store.Unban(steam, (long)state.Clock());
        if (!lifted) return (null, 404, $"{steam} is not banned");
        var account = state.Store.AccountBySteam(steam);
        var keys = state.Store.BannedKeysOf(account, steam);
        return (new BanResult(steam, account, PcStillBanned: keys.Count > 0 ? keys : null, Released: released.Count > 0 ? released : null, HoldError: holdError), 200, null);
    }

    /// <summary>`admin rename`: the account (user id or handle) gets a new handle, checked as a sign-up checks it (<see cref="Handles.Problem"/>; unique in any case, and not reserved for another player). The operator's rename ignores
    /// the cooldown of a player's own and does not start it (<see cref="Handles.Own"/> is the player's, through the same <see cref="Store.Rename"/>). Without apply nothing is written.
    /// Status and Error say why Done is null: 400 not a handle, 404 unknown account, 409 taken by another account, reserved for another, or already its handle.</summary>
    public static (RenameResult? Done, int Status, string? Error) Rename(State state, string who, string handle, bool apply)
    {
        handle = handle.Trim();
        if (string.IsNullOrWhiteSpace(who) || ResolveAccount(state, who) is not { } id) return (null, 404, $"no account {who}");
        if (Handles.Problem(handle) is { } bad) return (null, 400, bad);
        var old = state.Store.HandleOf(id)!;
        if (old == handle) return (null, 409, $"account {id} is {handle} already");
        var days = state.RenameCooldownDays;
        if (state.Store.Rename(id, handle, apply, self: false, (long)state.Clock(), days).Refusal is { } refused)
            return (null, 409, refused == "reserved" ? $"the name {handle} is reserved for the player who left it less than {days} days ago" : $"the name {handle} belongs to another player");
        if (apply) Console.WriteLine($"admin rename: account {id} {old} is now {handle}");
        return (new RenameResult(id, old, handle, apply), 200, null);
    }

    /// <summary>The arguments after `admin rename`: the account, the new handle and `--apply`, the option anywhere; null when they are not that.</summary>
    public static (string Account, string Handle, bool Apply)? ParseRenameArgs(string[] a)
    {
        var words = a.Where(w => w != "--apply").ToArray();
        var apply = a.Length - words.Length;
        return apply > 1 || words.Length != 2 || words.Any(w => w.StartsWith("--", StringComparison.Ordinal)) ? null : (words[0], words[1], apply == 1);
    }

    /// <summary>The longest reason of a revoke, in characters (the player reads it in the inbox).</summary>
    public const int MaxReason = 500;

    /// <summary>The arguments after `admin revoke`: the account (user id or handle) first, then `--delete`, `--force`, `--apply` in any order and the reason (every other word, joined by spaces, at most <see cref="MaxReason"/> characters);
    /// null when they are not that (no account, an unknown or repeated option, a reason that is too long).</summary>
    public static (string Account, bool Delete, bool Force, bool Apply, string Reason)? ParseRevokeArgs(string[] a)
    {
        if (a.Length == 0 || a[0].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(a[0])) return null;
        bool delete = false, force = false, apply = false;
        List<string> words = [];
        foreach (var w in a.Skip(1))
            if (w == "--delete" && !delete) delete = true;
            else if (w == "--force" && !force) force = true;
            else if (w == "--apply" && !apply) apply = true;
            else if (w.StartsWith("--", StringComparison.Ordinal)) return null;
            else words.Add(w);
        var reason = string.Join(' ', words);
        return reason.Length > MaxReason ? null : (a[0], delete, force, apply, reason);
    }

    /// <summary>The arguments after `admin rescore`: `[--account <id or handle>] [--kill <id>] [--apply]` in any order; null when they are not that
    /// (an unknown or repeated option, a missing or non-numeric value, `--kill` without `--account`: kill ids are per account).</summary>
    public static (string? Account, long? Kill, bool Apply)? ParseRescoreArgs(string[] a)
    {
        string? account = null;
        long? kill = null;
        var apply = false;
        for (var i = 0; i < a.Length; i++)
            if (a[i] == "--apply" && !apply)
                apply = true;
            else if (a[i] == "--account" && account is null && i + 1 < a.Length && !string.IsNullOrWhiteSpace(a[i + 1]))
                account = a[++i];
            else if (a[i] == "--kill" && kill is null && i + 1 < a.Length && long.TryParse(a[i + 1], out var k) && k > 0)
                (kill, i) = (k, i + 1);
            else
                return null;
        return kill is not null && account is null ? null : (account, kill, apply);
    }

    static ProblemHttpResult NoAccount(string who) =>
        TypedResults.Problem($"no account {who}", statusCode: 404, title: "Unknown account");

    static ProblemHttpResult NoState() =>
        TypedResults.Problem("no connect sample in the install to seed the player state from", statusCode: 503, title: "Player state off");

    /// <summary>`POST /admin/accounts/{account}/message` (account given) and `POST /admin/message` (null: every account).</summary>
    static Results<Ok<MessageSent>, ProblemHttpResult> Message(State? state, string? account, string? text)
    {
        if (state is null)
            return NoState();
        if (AdminMessages.Refuse(text) is { } why)
            return TypedResults.Problem(why, statusCode: 400, title: "Bad message");
        long? only = null;
        if (account is not null && (string.IsNullOrWhiteSpace(account) || (only = ResolveAccount(state, account)) is null))
            return NoAccount(account);
        return TypedResults.Ok(new MessageSent(AdminMessages.Send(state.Store, only, text!)));
    }

    static ProblemHttpResult NoReports() =>
        TypedResults.Problem("problem reports are kept by a community server (offline_mode false)", statusCode: 503, title: "Reports off");

    public sealed record Status(
        [property: Description("Player state database, null when off")] string? StateDb,
        [property: Description("Install archive entries served")] int ArchiveEntries,
        [property: Description("Lines in the miss log")] int Misses);

    public sealed record ClosedValueStatus(
        [property: Description("settings.json `closed_value_file` is set")] bool Set,
        [property: Description("Size of the value held, null when there is none")] int? Bytes,
        [property: Description("SHA-256 of the value held, null when there is none")] string? Sha256,
        [property: Description("Game starts per UTC day that got no value, newest first")] List<ClosedValueDay> Missing);

    public sealed record ItemGrant(
        [property: Description("Catalogue item id")] long? ItemId,
        [property: Description("Number of full stacks, 1 to 1000")] int Count = 1);

    public sealed record ItemGrantResult(long ItemId, int Count, string Name);

    public sealed record CurrencyGrant(
        [property: Description("`em` or `gm`")] string? Currency,
        [property: Description("Amount to add; negative takes (at most 2^53 either way)")] double? Amount);

    public sealed record Balance(string Currency, double Amount);
    public sealed record BanResult([property: Description("The Steam id (17 digits)")] string Steam, [property: Description("The account of that Steam id that was banned or unbanned; null: it has none")] long? Account,
        [property: Description("With `withIps`: the ranges banned and the addresses skipped"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AccountIpBans? Addresses = null,
        [property: Description("Unban: the device keys of its PCs that stay banned (`admin unban-device` lifts one)"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? PcStillBanned = null,
        [property: Description("Ban: the archived profiles it put on hold"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<Holds.Profile>? Held = null,
        [property: Description("Ban: the account's archived profiles that were held already and keep their reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<Holds.Profile>? AlreadyHeld = null,
        [property: Description("Ban: the archived profile of the account's name, not held: a name is no proof"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<Holds.Profile>? NameOnly = null,
        [property: Description("Unban: the archived profiles whose hold it released"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<Holds.Profile>? Released = null,
        [property: Description("Why profile holds could not be set or released; the ban or unban itself was done"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HoldError = null);

    public sealed record IpUnbanResult([property: Description("The range lifted")] string Range, [property: Description("True: its Cloudflare rule is still there")] bool Pending);

    public sealed record IpSyncResult(int Created, int Removed, int Failed);

    public sealed record RenameResult([property: Description("The account's user id")] long Account, [property: Description("Its handle before")] string Old, [property: Description("Its handle now (dry run: the one it would get)")] string New,
                                      [property: Description("true: written; false: a dry run")] bool Applied);
    public sealed record MessageText([property: Description("Plain text, 1 to 2000 characters")] string? Text);
    public sealed record MessageSent([property: Description("How many accounts got the message")] int Sent);

    public sealed record SpawnList(List<Spawner.Entry> Entries, List<Spawner.Applied> Applied);
    public sealed record SpawnRemoved(int Removed);
    public sealed record RescoreResult(long Account, int Rescored, int Paid, long Gms, List<State.RescoredHarvest> Harvests);
    public sealed record TaxidermyUndone(long Kill, [property: Description("em or gm, null for a harvest marked before the price existed")] string? Currency, [property: Description("What was given back, 0 for none")] long Refunded);
    public sealed record SpawnWake(long? PopulationId, int? Group);
}
