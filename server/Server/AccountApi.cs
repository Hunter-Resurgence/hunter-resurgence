// The account's own data on the website's host, for the signed-in player (the session cookie): buy from the store, upload a backup zip, see
// what became of it, delete everything. The website's pages call these from their server over SERVER_URL; the backup tool and the launcher
// call them on the public domain, so the reverse proxy routes /account/ here. Online only. docs/server/restore.md#upload-a-backup-zip.
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using static Resurgence.Server.Replay;

namespace Resurgence.Server;

public static class AccountApi
{
    static Reply Json(int status, JsonNode body, params string[] cookies) =>
        new(status, [("Content-Type", "application/json"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff"),
                     .. cookies.Select(c => ("Set-Cookie", c))], Py.DumpBytes(body), "account");

    static Reply Outcome(UploadOutcome o) =>
        Json(o.Status, new JsonObject { ["status"] = o.Kind, ["message"] = o.Message, ["report"] = o.Report });

    static Reply Refuse(int status, string kind, string message) => Outcome(new(status, kind, message));

    /// <summary>Counts one call of a write route (<see cref="State.WriteRetryAfter"/>): null, or past the account's cap the 429 `rate_limited` with its `Retry-After`.</summary>
    static Reply? WriteLimited(State state, long account, State.Write route)
    {
        if (state.WriteRetryAfter(account, route) is not (var wait and > 0)) return null;
        return TooMany(wait > 60 ? "Too many requests today: wait until 00:00 UTC." : "Too many requests: wait a minute.", wait);
    }

    /// <summary>The 429 `rate_limited` with its `Retry-After`.</summary>
    static Reply TooMany(string message, int wait)
    {
        var r = Refuse(429, "rate_limited", message);
        r.Headers.Add(("Retry-After", wait.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return r;
    }

    /// <summary>The request is logged with an empty body, so an upload is never buffered for the log (a refused one is never read at all).</summary>
    internal static void NoBody(HttpContext ctx)
    {
        var r = ctx.Request;
        var headers = r.Headers;
        ctx.Items[typeof(Req)] = new Req(r.Method, r.Host.Host.ToLowerInvariant(), r.Path.Value ?? "", r.QueryString.Value?.TrimStart('?') ?? "",
            k => headers.TryGetValue(k, out var v) && v.Count > 0 ? v[0] : null, [], r.IsHttps);
    }

    /// <summary>A body over one request's limit is refused unread; otherwise the limit is set, so a chunked one stops there too.</summary>
    internal static bool Oversized(HttpContext ctx, long max = Uploads.MaxPartBytes)
    {
        if (ctx.Request.ContentLength > max) return true;
        ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = max;
        return false;
    }

    /// <summary>The query's `lang`, the language of the texts a page asks for (the launcher's code: `fr`, `pt-BR`); null for none. The store's pages (<see cref="CatalogApi"/>) ask the same way.</summary>
    internal static string? Lang(HttpContext ctx) => ctx.Request.Query["lang"].FirstOrDefault();

    /// <summary>A state-changing request comes from our own page: a same-origin Origin, or the header a cross-site form cannot set.</summary>
    static bool OwnPost(HttpContext ctx)
    {
        var r = ctx.Request;
        return r.Method is "POST" or "PUT" && (r.Headers.Origin.Count > 0 ? r.Headers.Origin[0] == $"https://{r.Host.Host.ToLowerInvariant()}" : r.Headers.ContainsKey("X-Requested-With"));
    }

    public static void MapAccount(this WebApplication app, Game game)
    {
        if (app.Services.GetService<Uploads>() is not { } uploads || app.Services.GetService<Claims>() is not { } claims) return;
        var state = game.State!;
        var reports = app.Services.GetRequiredService<ProblemReports>();
        var discord = app.Services.GetService<LinkedRoles>();
        var site = $"https://{game.Web}";  // the avatar pictures are on the website's own host, like the gallery's
        var group = app.MapGroup("/account").RequireHost(game.Web).WithGroupName("game").WithTags("Account (web_host, session cookie)");

        long? Account(HttpContext ctx) => SignIn.CookieOf(ctx.Request.Headers.Cookie.ToString(), SignIn.SessionCookie) is { } c ? state.Store.ResolveWebSession(c) : null;

        group.MapGet("/restore", (HttpContext ctx) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var (restored, review, decisions, room) = uploads.Status(account);
                return Json(200, new JsonObject
                {
                    ["restoredUserId"] = restored,
                    ["review"] = new JsonArray([.. review.Select(x => (JsonNode?)new JsonObject { ["ts"] = x.Ts, ["note"] = x.Note, ["format"] = x.Format })]),
                    ["room"] = room,
                    ["decisions"] = new JsonArray([.. decisions.Select(x => (JsonNode?)new JsonObject
                    {
                        ["ts"] = x.Ts, ["kind"] = x.Kind, ["userId"] = x.UserId, ["handle"] = x.Handle, ["handleKept"] = x.HandleKept, ["reason"] = x.Reason,
                    })]),
                });
            })
            .WithName("AccountRestoreStatus").WithSummary("What became of the player's uploads")
            .WithDescription("`restoredUserId`: the backup's user id the account restored (once), or null; `review`: the zips kept for the operator, each with its time, note "
                             + "(the reason of a refused approve) and `format` (`ours`: our backup tool's zip, `other`: another tool's); `room`: the account can store one more zip (false at its file or byte limit); `decisions`: what the operator decided, each `{ts, kind: restored|rejected|refused, userId, handle, handleKept, reason}`.");

        group.MapGet("/archive", (HttpContext ctx) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var name = ctx.Request.Query["name"].ToString();
                if (name.Length == 0)
                    return Json(200, new JsonObject
                    {
                        ["enabled"] = claims.Enabled,
                        ["claimed"] = claims.Of(account) is { } c ? new JsonObject { ["state"] = c.State == "revoked" ? "rejected" : c.State, ["handle"] = c.Handle, ["ts"] = c.Ts } : null,  // a revoked claim reads as a rejected one: it stays the account's one claim
                    });
                var found = claims.Lookup(account, name, ctx.Items[Req.IpKey] as string);
                if (found.Limited) return Json(429, new JsonObject { ["status"] = "limit", ["message"] = "You used your lookups for today. Try again tomorrow." });
                if (found.Player is not { } p) return Json(200, new JsonObject { ["found"] = false });
                return Json(200, new JsonObject
                {
                    ["found"] = true, ["handle"] = p.Handle, ["hunterscore"] = p.Hunterscore, ["items"] = p.Items, ["trophies"] = p.Trophies, ["lodges"] = p.Lodges,
                    ["skills"] = p.Skills, ["skillsEstimated"] = p.SkillsEstimated, ["statistics"] = p.Statistics, ["achievements"] = p.Achievements, ["nameFree"] = found.NameFree,
                });
            })
            .WithName("AccountArchive").WithSummary("Look up an archived profile by name, or the account's own claim (no `name`)")
            .WithDescription("With `name`: one of the account's 5 lookups of the UTC day. `{found: false}`, or `{found: true, handle, hunterscore, items, trophies, lodges, skills, skillsEstimated, statistics, achievements, nameFree}` "
                             + "(counts and flags of what a claim would restore; `nameFree`: the archived handle could be taken); `429` `{status: limit}` over the limit. Without `name`: `{enabled, claimed}`, "
                             + "`claimed` null or the account's claim `{state: waiting|restored|rejected, handle, ts}`. `enabled` false: the server has no archive.")
            .QueryParams(("name", "The archived handle, any case, exact"))
            .Produces(200, contentType: "application/json");

        group.MapPost("/archive/claim", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                string One(string key) => form.TryGetValue(key, out var v) ? v[0] : "";
                var o = claims.Claim(account, One("name"), One("old_name") == "1", One("confirm") == "overwrite", announce: true, website: Lang(ctx));
                if (o.Kind != "review") Console.WriteLine($"claim of account {account}: {o.Kind}");
                return Outcome(new(o.Status, o.Kind, o.Message));
            })
            .WithName("AccountArchiveClaim").WithSummary("Claim an archived profile (form `name`, `old_name=1|0`, `confirm=overwrite`)")
            .WithDescription("One claim per account, ever. The archived profile replaces the account's items, achievements, trophies and lodges (items bought or got here and higher skills stay); the user id never changes. Below hunterscore 10,000 it is restored at once "
                             + "(`restored`); from 10,000, or when another account claimed the same profile, an operator decides (`review`). `confirm=overwrite` is needed when the account has played (else `409` `confirm`). "
                             + "Answers `{status, message}`: `restored`, `review`, `refused` (409), `unknown` (404), `limit` (429) or `confirm` (409). `old_name=1` takes the archived handle when it is allowed and free.")
            .Produces(200, contentType: "application/json");

        // one line per upload outcome: a refused upload keeps nothing, so the log is its only record (the request line has no account or kind)
        Reply Logged(long account, UploadOutcome o)
        {
            if (o.Kind != "received") Console.WriteLine($"upload of account {account}: {o.Kind}: {State.Printable(o.Message.ReplaceLineEndings(" "), int.MaxValue, '?')}"); // a reader's message can quote the zip
            return Outcome(o);
        }

        // an upload's requests: our own page, signed in; the body is never buffered for the log
        async Task<Reply> Upload(HttpContext ctx, Func<long, Task<Reply>> then)
        {
            NoBody(ctx);
            if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
            if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
            return await then(account);
        }

        group.MapPost("/restore", Task<Reply> (HttpContext ctx) => Upload(ctx, async account =>
            {
                if (Oversized(ctx)) return Logged(account, new(413, "too_large", TooLarge));
                if (uploads.Full(account) is { } full) return Logged(account, full);
                if (uploads.Start(account) is not { } id) return Logged(account, new(429, "busy", Busy));
                try
                {
                    var part = await uploads.Part(account, id, 0, ctx.Request.Body);
                    return Logged(account, part.Kind == "received" ? await uploads.Finish(account, id) : part);
                }
                finally
                {
                    uploads.Drop(id);
                }
            }))
            .WithName("AccountRestore").WithSummary("Upload a backup zip in one request (raw body)")
            .WithDescription("The zip is the request body (at most 90 MiB; a larger zip is sent in parts, below), one upload at a time per account. A readable zip is kept for an operator "
                             + "and never restored automatically (`server review approve <id>`). "
                             + "Answers `{status, message}`: status `review`, `already`, `taken`, `invalid`, `busy`, `quota` (too many zips or bytes already stored for the operator), `paused` (the server takes no uploads for now) or `too_large`.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/restore/start", Task<Reply> (HttpContext ctx) => Upload(ctx, account => Task.FromResult(
                uploads.Full(account) is { } full ? Logged(account, full)
                : uploads.Start(account) is { } id ? Json(200, new JsonObject { ["status"] = "started", ["id"] = id, ["partBytes"] = Uploads.MaxPartBytes })
                : Logged(account, new(429, "busy", Busy)))))
            .WithName("AccountRestoreStart").WithSummary("Start an upload of a backup zip in parts")
            .WithDescription("Answers `{status: started, id, partBytes}`: send the zip in parts of at most `partBytes` to `POST /account/restore/<id>/<part>`, "
                             + "then `POST /account/restore/<id>/finish`. One upload at a time per account: a start drops the account's upload that waits for its next part (`429` `busy` while a part is received); one that gets no part for 30 minutes is deleted.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/restore/{id}/{part:int:min(0)}", (HttpContext ctx, string id, int part) => Upload(ctx, async account =>
                Logged(account, Oversized(ctx) ? new(413, "too_large", TooLarge) : await uploads.Part(account, id, part, ctx.Request.Body))))
            .WithName("AccountRestorePart").WithSummary("One part of an upload (raw body)")
            .WithDescription("Part `<part>`, from 0, in order, at most 90 MiB: the server appends it to the upload's file. The last part may be sent again (it replaces itself). "
                             + "Answers `{status: received}`; `409` `invalid` for a part out of order, `404` `invalid` for an upload not open, `413` `too_large` when the zip passes 1 GiB (the upload ends).")
            .Produces(200, contentType: "application/json");

        group.MapPost("/restore/{id}/finish", (HttpContext ctx, string id) => Upload(ctx, async account => Logged(account, await uploads.Finish(account, id))))
            .WithName("AccountRestoreFinish").WithSummary("Finish an upload: the joined zip is read like a zip sent at once")
            .WithDescription("Answers what `POST /account/restore` answers; the upload ends whatever the outcome.")
            .Produces(200, contentType: "application/json");

        var deleting = new System.Collections.Concurrent.ConcurrentDictionary<long, byte>();

        group.MapPost("/delete", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                if (!form.TryGetValue("confirm", out var c) || c[0] != "delete")
                    return Refuse(400, "invalid", "Deleting needs confirm=delete.");
                if (uploads.Busy(account) || reports.Busy(account)) return Refuse(429, "busy", "An upload or report of yours is still being processed. Try again in a minute.");
                if (!deleting.TryAdd(account, 0)) return Refuse(429, "busy", AccountBusyException.Text);  // one delete of an account at a time: one evidence archive
                try
                {
                    Uploads.EvidenceKept kept;
                    try
                    {
                        using var one = state.RestoreLock(account).TryEnter() ?? throw new AccountBusyException();  // nothing restores into what is being archived
                        kept = uploads.KeepEvidence(account);  // before Discord's unlink, which deletes the link row
                    }
                    catch (AccountBusyException e)
                    {
                        return Refuse(429, "busy", e.Message);
                    }
                    catch (EvidenceException)  // logged by KeepEvidence; nothing was deleted
                    {
                        return Refuse(500, "failed", "Your account could not be deleted right now. It is still there; try again later.");
                    }
                    var deleted = false;
                    try
                    {
                        if (discord is null) uploads.Delete(account, kept, request: true);
                        else
                        {
                            state.BeforeDiscordStep?.Invoke();
                            if (state.Restoring(account)) throw new AccountBusyException();  // before Discord's access is revoked
                            await discord.UnlinkAsync(account, () => uploads.Delete(account, kept, request: true));  // Discord's access is revoked first, with no push in between
                        }
                        deleted = true;
                    }
                    catch (AccountBusyException e)
                    {
                        return Refuse(429, "busy", e.Message);
                    }
                    catch (DeleteRefusedException)  // logged by Delete; the account and its rows stay (some pictures may be gone already)
                    {
                        return Refuse(500, "failed", "Your account could not be deleted right now. It is still there; try again later.");
                    }
                    finally  // busy, or Discord's side failed before the delete ran
                    {
                        if (!deleted) uploads.TellNotDeleted(account, kept);
                    }
                    return Json(200, new JsonObject { ["status"] = "deleted", ["message"] = "Your account was deleted." },
                                $"{SignIn.SessionCookie}=; Path=/; Max-Age=0; HttpOnly; Secure; SameSite=Lax");
                }
                finally
                {
                    deleting.TryRemove(account, out _);
                }
            })
            .WithName("AccountDelete").WithSummary("Delete the account (form `confirm=delete`)")
            .WithDescription("Deletes the account's rows (crash reports included), tokens, sessions, kept backup zips, problem reports and photos, its Steam id and handle. Signs the browser out. A linked Discord account first loses its two roles on the Discord server (with the role bot) and its role connection, and Discord's access is revoked (best effort: a failure is logged and the delete goes on). Kept: the Steam id and the time of the delete, for the 24-hour claim cooldown (removed by the next daily cleanup after that), and a ban record of the Steam id, if it was ever banned (Steam id, time, reason, lift time). The answer is the same for every account; `500` `failed` when the account could not be deleted: it is still there (some pictures may be gone already). `429` `busy` while an upload, a report, a restore or another delete of the account is at work.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/report", async (HttpContext ctx) =>
            {
                NoBody(ctx);  // a zip is never buffered for the log
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var (now, trigger) = (Store.Now(), ctx.Request.Headers["X-Report-Trigger"].ToString());
                if (reports.Begin(account, trigger, ctx.Request.ContentLength, now) is { } refused)
                    return Outcome(refused);
                try
                {
                    ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = ProblemReports.MaxBytes + 1;  // a chunked body has no length to check
                    using var zip = new MemoryStream();
                    try
                    {
                        await ctx.Request.Body.CopyToAsync(zip);
                    }
                    catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
                    {
                        return Refuse(413, "too_large", "A problem report is at most 6 MB.");
                    }
                    var (no, reference) = reports.Save(account, trigger, zip.ToArray(), now);
                    return no is { } failed ? Outcome(failed) : Json(200, new JsonObject { ["reference"] = reference });
                }
                finally
                {
                    reports.End(account);
                }
            })
            .WithName("AccountReport").WithSummary("Send a problem report: the zip as the body, header `X-Report-Trigger`")
            .WithDescription("The launcher's problem report (a zip of at most 6 MiB) from the signed-in player (`hr_session` cookie, header `X-Requested-With`). `X-Report-Trigger` is `manual`, `short`, `exitcode`, `nowindow` or `patch`. "
                             + "`200` `{reference}` (`p<account>-<8 hex>`; the same zip twice is one report); `401` not signed in; `400` a trigger that is none of those or a body that is no zip; `413` over 6 MiB; "
                             + "`429` a report of the account is being received, or it sent 10 in the last 24 h (`manual` reports and automatic ones are counted apart); `507` the data disk has less than `upload_min_free_bytes` free. Kept 30 days for the operator; removed by `POST /account/delete`.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/buy", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                string One(string key, string missing) => form.TryGetValue(key, out var v) ? v[0] : missing;
                if (WriteLimited(state, account, State.Write.Store) is { } limited) return limited;
                if (!long.TryParse(One("id", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    || !int.TryParse(One("count", "1"), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                    return Refuse(400, "invalid", "Buying needs a number id and count.");
                var gms = One("wallet", "GOLD") switch { "GOLD" => false, "SILVER" => true, _ => (bool?)null };
                if (gms is null) return Refuse(400, "invalid", "The wallet is GOLD (em$) or SILVER (gm$).");
                long price = 0;
                if (form.TryGetValue("price", out var prices) && !long.TryParse(prices[0], NumberStyles.None, CultureInfo.InvariantCulture, out price))
                    return Refuse(400, "invalid", "The price is a whole number.");
                var (balance, rose) = state.WebBuy(account, id, One("bundle", "0") == "1", count, gms.Value, prices is null ? null : price);
                return balance is not null ? Json(200, new JsonObject { ["status"] = "bought", [gms.Value ? "gms" : "ems"] = balance })
                    : rose ? Refuse(409, "price_changed", "The price is higher than the one that was shown: nothing was charged. Open the store again.")
                    : state.NotSold(id, One("bundle", "0") == "1") ? Refuse(409, "not_sold", "The store does not sell this: nothing was charged.")
                    : Refuse(409, "refused", $"This is not for sale, you do not have enough {(gms.Value ? "gm$" : "em$")}, or you own as many as allowed.");
            })
            .WithName("AccountBuy").WithSummary("Buy from the store with em$ or gm$ (form `id`, `count`, `wallet`, `bundle=1` for a bundle, `price` shown)")
            .WithDescription("The item or bundle of `GET /catalog/store` at its price (the sale price while a `store_sales` sale applies): `wallet` `GOLD` (the default) pays the em$ price, `SILVER` the gm$ price (an item or a bundle: docs/server.md#the-store-catalogue). "
                             + "Answers `{status: bought, ems}` or `{status: bought, gms}` (the new balance of the wallet paid), 400 `invalid` for another wallet, "
                             + "or 409 `not_sold` for something the store does not sell (any more), `refused` for a balance too low or an own limit reached. With `price`, the price the page showed for all of it, a purchase that costs more now is refused with 409 `price_changed` and nothing is charged; one that costs less is charged at the lower price. The game gets the items with its next heartbeat or connect.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/hunt/end", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                return Json(200, new JsonObject { ["status"] = form.TryGetValue("session", out var sessions) && state.EndHunt(account, sessions[0]) ? "ended" : "none" });
            })
            .WithName("AccountHuntEnd").WithSummary("End the account's open hunt now (the launcher saw the game exit)")
            .WithDescription("Closes the signed-in account's own open hunt the way the stale-hunt timer does after its timeout (docs/server.md#the-hunt-ends-with-the-game), and leaves the multiplayer game as the timer does (a host's hunt closing leaves the others' hunts and the session as they are); other hunters' hunts are not touched. The form `session` is a token of the launch the game was started for, and counts only while that launch is the account's latest (a later start is never ended by an older game's call). "
                             + "Answers `{status: ended}`, or `{status: none}` when no hunt was open or the launch is not the latest (nothing changes), 401 `signed_out`, or 400 `invalid`.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/sell", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                if (WriteLimited(state, account, State.Write.Store) is { } limited) return limited;
                if (!form.TryGetValue("guid", out var guids) || !long.TryParse(guids[0], NumberStyles.None, CultureInfo.InvariantCulture, out var guid))
                    return Refuse(400, "invalid", "Selling needs the number guid of a copy.");
                long refund = 0;
                if (form.TryGetValue("refund", out var refunds) && !long.TryParse(refunds[0], NumberStyles.None, CultureInfo.InvariantCulture, out refund))
                    return Refuse(400, "invalid", "The refund is a whole number.");
                var (offer, balance, why) = state.WebSell(account, guid, refunds is null ? null : refund);
                return offer is null
                    ? Refuse(409, why, why == "price_changed" ? "The amount offered has changed: nothing was sold. Open the inventory again." : "This copy cannot be sold back.")
                    : Json(200, new JsonObject { ["status"] = "sold", ["currency"] = offer.Currency, ["refund"] = offer.Refund, ["balance"] = balance });
            })
            .WithName("AccountSell").WithSummary("Sell an unused item back to the store (form `guid`, `refund`)")
            .WithDescription("The copy `guid` of `GET /account/inventory`, in the lodge and bought here or restored (docs/server.md#selling-back): it is removed and 40 % of the price paid (rounded down) is paid in the currency paid, "
                             + "with the wallet row `Sold: <item>`. With `refund`, the amount the page showed, a sale that would pay another one is refused (`price_changed`). Answers `{status: sold, currency: em|gm, refund, balance}`, 409 with `status` the reason (`unknown`, `hunting`, `equipped`, `placed`, `ammunition`, `consumable`, `license`, "
                             + "`lodge`, `service`, `start_kit`, `not_sold`, `no_proof`, `no_wallet`, `too_cheap`, `price_changed`; nothing changes), 401 `signed_out`, or 400 `invalid`. The game gets the balance with its next heartbeat and the inventory at its next connect.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/harvests/{kill}/taxidermize", async (HttpContext ctx, string kill) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                if (WriteLimited(state, account, State.Write.Store) is { } limited) return limited;
                if (ctx.Request.ContentLength is null or > 1024) return Json(400, new JsonObject { ["error"] = "invalid" });
                JsonObject? body = null;
                try { body = JsonNode.Parse(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync()) as JsonObject; }
                catch (System.Text.Json.JsonException) { }
                var (product, currency) = ((body?["product"] as JsonValue)?.TryGetValue<string>(out var p) == true ? p : null, (body?["currency"] as JsonValue)?.TryGetValue<string>(out var c) == true ? c : null);
                if (product is not (State.TAXIDERMY or State.SKULL) || currency is not ("ems" or "gms"))
                    return Json(400, new JsonObject { ["error"] = "invalid" });
                if (!long.TryParse(kill, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    return Json(404, new JsonObject { ["error"] = "unknown" });
                var (status, error) = state.Taxidermize(account, id, product, currency == "gms" ? "gm" : "em");
                if (status != 200)
                    return Json(status, status == 402 ? new JsonObject { ["error"] = error, ["currency"] = currency } : new JsonObject { ["error"] = error });
                var wallet = state.Wallet(account);
                return Json(200, new JsonObject { ["done"] = product, ["ems"] = wallet["em"] is { } em ? Py.L(em) : 0, ["gms"] = wallet["gm"] is { } gm ? Py.L(gm) : 0 });
            })
            .WithName("AccountTaxidermize").WithSummary("Taxidermize or mount the skull of the player's own harvest (JSON `product`, `currency`)")
            .WithDescription("`{product: taxidermy|skull, currency: ems|gms}` (the `hr_session` cookie, header `X-Requested-With`): the price of the facts file (10 em$ or 2,000 gm$) is taken, the wallet gets the store item's row (`Taxidermy (immediate)`, "
                             + "or the skull mount's) and the game its new balance with the next heartbeat. 200 `{done, ems, gms}` (the wallet after); 402 `{error: not_enough, currency}`; 409 `{error: already}` (once only, either product); "
                             + "410 `{error: too_late}` (72 hours after the harvest, for a harvest made before the taxidermy went live 72 hours after that day); 403 `{error: disqualified}` (the ammunition rule judges the kill unethical); 404 for a kill that is unknown, a restored one or another player's; 400 for a body that is not as shown or a skull for a species that has none. "
                             + "The harvest's `taxidermy` field of `GET /hunters/<handle>/hunts/<id>` tells what is offered.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/wallet/spent", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.WalletSpent(account))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountWalletSpent").WithSummary("The player's totals spent")
            .WithDescription("`{spent, silver_spent}` as `Wallet/spent` answers it: em$ and gm$ paid, restored plus this server's purchases.")
            .Produces(200, contentType: "application/json");

        foreach (var (kind, currency) in new[] { ("ems", "em"), ("gms", "gm") })
            group.MapGet($"/wallet/{kind}", (HttpContext ctx) => Account(ctx) is { } account
                    ? Json(200, state.WalletPage(account, currency, long.TryParse(ctx.Request.Query["offset"], NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ? offset : 0))
                    : Refuse(401, "signed_out", "Sign in first."))
                .WithName($"AccountWallet{char.ToUpperInvariant(kind[0])}{kind[1..]}").WithSummary($"The player's {currency}$ history, one page (query `offset`)")
                .WithDescription($"The rows of `Wallet/{(currency == "em" ? "transactions" : "silver_transactions")}`: {State.WalletPageSize} rows from `offset`, newest first.")
                .QueryParams(("offset", "Rows to skip"))
                .Produces(200, contentType: "application/json");

        group.MapPost("/gallery/delete", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                try
                {
                    return form.TryGetValue("id", out var id) && long.TryParse(id[0], NumberStyles.None, CultureInfo.InvariantCulture, out var photo) && state.DeletePhoto(account, photo, request: true)
                        ? Json(200, new JsonObject { ["status"] = "deleted" })
                        : Refuse(404, "invalid", "This is not a photo of yours.");
                }
                catch (AccountBusyException e) { return Refuse(429, "busy", e.Message); }
            })
            .WithName("AccountGalleryDelete").WithSummary("Delete a photo of the player's own gallery (form `id`)")
            .WithDescription("Deletes the photo's row and files: `{status: deleted}`; 404 `invalid` for an id that is none of the player's photos. `429` `busy` while a restore or delete of the account is at work, or too many picture requests of the account wait.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/gallery/zip", (HttpContext ctx) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                if (!state.EnterZip(account)) return Refuse(429, "busy", ZipBusy);
                ctx.Response.OnCompleted(() =>  // runs once the reply is sent, or the client is gone
                {
                    state.LeaveZip(account);
                    return Task.CompletedTask;
                });
                try
                {
                    return new Reply(200, [("Content-Type", "application/zip"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff")], state.GalleryZip(account, ctx.RequestAborted), "account");
                }
                finally
                {
                    state.ZipMade();
                }
            })
            .WithName("AccountGalleryZip").WithSummary("The player's own gallery as a zip of its pictures")
            .WithDescription("The pictures of `Gallery/list` (full size, one JPEG each, named by their link). At most 8 zips at once, one per account, until it has been sent: a further request is refused, 429 `busy`.")
            .Produces(200, contentType: "application/zip");

        // one line per trophy shot not accepted (the reason only: never the file's name, which is the player's); an accepted one writes nothing, the request line has no account or kind
        Reply Shot(long account, UploadOutcome o)
        {
            if (o.Kind is not ("review" or "has_picture" or "already")) Console.WriteLine($"shot of account {account}: {o.Kind}: {o.Message.ReplaceLineEndings(" ")}");
            return Outcome(o);
        }

        group.MapPost("/shots", async Task<Reply> (HttpContext ctx) =>
            {
                NoBody(ctx);
                var signedIn = Account(ctx);
                if (!OwnPost(ctx))
                {
                    var notOwn = new UploadOutcome(400, "invalid", "This request is not from a page of this server.");
                    return signedIn is { } who ? Shot(who, notOwn) : Outcome(notOwn);  // signed out: no account to name
                }
                if (signedIn is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                // the limits come before the body is read: a refused request costs no memory
                var tooLarge = new UploadOutcome(413, "too_large", $"A trophy shot is at most {State.ShotMaxBytes >> 20} MB.");
                if (Oversized(ctx, State.ShotMaxBytes)) return Shot(account, tooLarge);
                if (!state.ShotRoom(account)) return Shot(account, new(429, "limit", $"At most {State.ShotsPerDay} files a day. Send the rest tomorrow."));
                if (!state.ShotDiskRoom(State.ShotMaxBytes)) return Shot(account, State.ShotPaused);
                if (!state.EnterShot(account)) return Shot(account, new(429, "busy", "Send one file at a time."));
                try
                {
                    using var body = new MemoryStream();
                    try
                    {
                        await ctx.Request.Body.CopyToAsync(body);
                    }
                    catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)  // a chunked body has no length to check first
                    {
                        return Shot(account, tooLarge);
                    }
                    return Shot(account, state.AddLocalShot(account, ctx.Request.Query["name"].FirstOrDefault() ?? "", body.ToArray()));
                }
                finally
                {
                    state.LeaveShot(account);
                }
            })
            .WithName("AccountShots").WithSummary("Send one trophy shot the game saved on the player's PC (raw JPEG body, query `name`: the file's name)")
            .WithDescription($"The body is the picture, at most {State.ShotMaxBytes >> 20} MB, one file a request; `name` is its file name, `<date> <time> - <reserve> - <animal> (<score>).jpg`. The picture must be one the game's encoder wrote "
                             + "(a filter, not a proof). It is never shown by itself: it is kept for an operator, with the player's own kill it looks like the picture of when exactly one kill fits (the animal, the reserve and a time that fits) and that has no picture yet. "
                             + "Answers `{status, message}`: `review` (kept; shown once an operator approves it), `has_picture` (every kill it fits has one: nothing kept), `already`, `invalid` (not a name or a picture of the game's), "
                             + $"`busy` (more than {State.ShotsAtOnce} files at once), `full` ({State.ShotReviewMax} files wait for the operator), `limit` ({State.ShotsPerDay} files a day), `paused` (the data volume is nearly full, 503) or `too_large`.")
            .QueryParams(("name", "The file's name"))
            .Produces(200, contentType: "application/json");

        group.MapGet("/loadouts", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, JsonNode.Parse(state.LoadoutsReply(account))!)
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountLoadouts").WithSummary("The player's saved loadouts, for the launcher's start picker")
            .WithDescription("What `GET /game/user/loadout` answers for the player: `[{name, color, items, id}]` ascending by id; `id` is the number `POST /auth/launch` takes as `loadout`.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/inventory", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.WebInventory(account, Lang(ctx)))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountInventory").WithSummary("The player's own items")
            .WithDescription("`{hunting, items: [{guid, id, name, variant, category, categoryName, units, slot, equipped, expires, sell}]}`, one row per owned copy, oldest first: name, variant and the store's sub-category are the catalogue's, `units` is null for an item that is not counted, `equipped` is a slot above 0, `expires` is the end of a license or timed item in unix seconds (0 for an unlimited one), null for an item with none; `sell` is `{currency, refund}` when the copy sells now, else null; an event item of a known kind (a rifle of an event, say) also has `kindCategory` and `kindCategoryName`, the store's sub-category of its kind, both left out otherwise; `hunting` is true while a hunt is open and alive, when no copy sells (docs/server.md#selling-back). Optional query `lang` (`fr`, `pt-BR`): name and variant in that language, English where it has none (docs/server.md#item-texts).")
            .Produces(200, contentType: "application/json");

        group.MapGet("/bundles", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.BundleOffers(account))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountBundles").WithSummary("What each store bundle costs the player now")
            .WithDescription("`{bundles: [{id, price, gms, owned, of, buyable}]}` for the bundles `GET /catalog/store` lists: a bundle gives at most the limit of each item and not again an item the player owns up to its limit, and its price drops by the share of those items "
                             + "(docs/server.md#ownership-limits). `price` is em$ and `gms` gm$ as `POST /account/buy` charges them (`wallet` `GOLD`, `SILVER`), `owned` of `of` items are not given again, `buyable` is false when the store does not sell the bundle or it would give nothing.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/placed", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.PlacedItems(account))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountPlaced").WithSummary("The player's own placed tents, callers, blinds, stands, tripods, towers, climbing ropes, bait sites and decoys, for the launcher's map")
            .WithDescription("`{items: [{id, reserve, kind, name, x, y}]}`: `id` is the item's guid (the number `POST /auth/launch` takes as `tent` for a tent), `reserve` the web's reserve number, `kind` one of "
                             + "`tent`, `caller`, `waterfowlblind`, `groundblind`, `treestand`, `tripod`, `deployabletower`, `climbing`, `decoy`, `bait` (a bait barrel), `feeder` (another bait site: a catalogue row with `bait_item`), `name` the catalogue's, `x` and `y` percent of the reserve's map picture, as the starts of `GET /catalog/reserves`. "
                             + "Only items in slot 23 with a position and a reserve.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/lodges", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.AccountLodges(account))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountLodges").WithSummary("The player's own trophy lodges, for Settings, Game Management")
            .WithDescription("`{lodges: [{id, name, locked, lodge_type}]}`: `id` is a string, `lodge_type` the lodge type's display name (null when unknown) (docs/server.md#game-management).")
            .Produces(200, contentType: "application/json");

        group.MapPut("/lodges/{id}/settings", async (HttpContext ctx, string id) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Oversized(ctx)) return Refuse(413, "too_large", "Too large.");
                using var body = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(body);
                var status = long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var lodge) ? state.SaveLodgeSettings(account, lodge, body.ToArray()) : 404;
                return status == 200 ? Json(200, new JsonObject { ["ok"] = true }) : Refuse(status, status == 404 ? "unknown" : "invalid", status == 404 ? "No such lodge." : "The name, lock or style is not valid.");
            })
            .WithName("AccountLodgeSettings").WithSummary("Rename, lock or unlock one of the player's lodges (JSON `{name, locked}`)")
            .WithDescription("What `PUT /game/user/lodges/<id>/settings` does, for the signed-in player's own lodge, with the website's `X-Requested-With` header: `200` `{ok: true}`, `400` for a body or name that is not valid, `404` for a lodge the player does not own.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/feeders", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.AccountFeeders(account))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountFeeders").WithSummary("The player's placed bait feeders, for Settings, Game Management")
            .WithDescription("`{feeders: [{id, item_id, name, reserve, reserve_name, x, y, bait_amount, bait_max, status, empty_at, active_at, penalty_until, bait_owned, bait_name, bait_units, bait_price: {em, gm}}], packs, refill_price: {em, gm}}` by reserve then id: `status` `active`, `inactive` or `penalty`, `empty_at` unix seconds (null for a feeder never filled), `active_at` unix seconds an inactive feeder with bait turns active (else null), "
                             + "`penalty_until` unix seconds the penalty of a feeder in penalty ends (else null), "
                             + "`bait_owned` the units of its bait the player holds, `bait_units` and `bait_price` the stack and the price of a stack the store sells (0: not sold in that currency), `packs` the refill-pack uses held (docs/server.md#game-management).")
            .Produces(200, contentType: "application/json");

        group.MapPost("/feeders/{id}/refill", async (HttpContext ctx, string id) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Oversized(ctx)) return Refuse(413, "too_large", "Too large.");
                if (WriteLimited(state, account, State.Write.Store) is { } limited) return limited;
                using var body = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(body);
                var (status, reply) = long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var guid) ? state.AccountRefill(account, guid, body.ToArray()) : (404, null);
                return reply is not null ? Json(200, reply) : Refuse(status, status == 404 ? "unknown" : "invalid", status == 404 ? "No such feeder." : "The currency or amount is not valid.");
            })
            .WithName("AccountFeederRefill").WithSummary("Refill one of the player's placed feeders (JSON `{currency: pack|em|gm, max_amount, buy_bait?, max_bait_price?, max_price?}`)")
            .WithDescription("What `POST /game/Inventory/refillBarrel` does, with the website's `X-Requested-With` header: `200` `{success, price, bait_price, bait_amount, empty_at}` (`success` false when there is no bait (and `buy_bait` is not true), room, pack or money, or the service costs more than `max_price`), `400` for a currency, amount (0 to 50), `buy_bait`, `max_bait_price` or `max_price` that is not valid, `404` for a feeder the player does not have.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/events", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.EventStatus(account))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountEvents").WithSummary("The player's seasonal events setting and the event that runs now")
            .WithDescription("`{play, locked, event}`: `play` is the player's own choice whether he plays seasonal events (on by default; kept while the event is locked), `locked` is true while the configured event has `opt_out` false (every player plays it, `POST` is refused), `event` the event that runs now as `{name, define, reserves}` (the game's reserve numbers, "
                             + "empty for every reserve; `drawn_reserves`, when there are any, are the other reserves where one of its animals is drawn or the event's `animals` list names one), or null outside its window or with none set. The launcher shows the event's pictures only while `play` is true or `locked` is. `locked` holds as long as the settings hold the lock, inside the event's window or not.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/donate", (HttpContext ctx) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var donation = state.Donation;  // one read: a reload between two reads must not mix two sets
                return Json(200, Donate.Reply(donation, Donate.Offered(donation) ? state.HuntSecondsHereOf(account) : 0));
            })
            .WithName("AccountDonate").WithSummary("What the Donate page needs: the threshold, the player's time played on this server and the ways to donate")
            .WithDescription("`{minHours, seconds, btc, eth, sol, ltc, kofi}`: `minHours` is the setting `donate_min_hours` (12 unless set; 0 hides the page for everyone), `seconds` the player's playtime on this server only, not the restored time "
                             + "(`huntSecondsHere`; 0 while the page is off: `minHours` 0 or no way set), and each way the setting `donate_<way>` (a coin's address, Ko-fi's link), null when the operator has not set it. The website and the launcher show the page and its menu entry when `minHours` is above 0, `seconds` is at least `minHours` hours and one way is set. 401 `signed_out`.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/events/panel", (HttpContext ctx) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var panel = state.EventPanel(account, Lang(ctx), site) ?? new JsonObject { ["event"] = null };
                return Json(200, panel) with { Note = $"{timer.Elapsed.TotalMilliseconds:F1} ms" };  // the panel's own time, in the log line (#1141)
            })
            .WithName("AccountEventPanel").WithSummary("The running event's panel: community missions, the player's event missions, store items")
            .WithDescription("For a player who plays seasonal events while an event runs: `{name, title, start, end, community, contributors, missions, items, campaign, competitions, banner, background}` (`start` and `end` unix seconds; `community` `[{id, title, progress, target, gm, em}]` "
                             + "with the divided target, `contributors` the top 10 `[{handle, count}]`, `missions` the player's `[{id, title, state, objectives: [{title, done}], rewards: [{kind: gm|em|item|trophy, amount, item_id, name, slot}]}]`, `items` `[{id, name}]`, "
                             + "`campaign` `{qualify, own, qualified, community, tiers: [{level, min, em, trophy, reached}], leaderboard: {rank, rows: [{rank, handle, avatar, count}]}, ends}` or null (docs/server.md, Seasonal events), "
                             + "`competitions` the running and upcoming competitions (those past their `visible_from`) `[{id, name, state, from, until, metric, order, own: {rank, value} | null, top: [{rank, handle, avatar, value}]}]` (`top` the best 3 of a running one; docs/server.md, Competitions), "
                             + "`banner` and `background` the names of the event's picture slots). Otherwise `{event: null}`. Optional query `lang`: the mission texts in that language (`fr`, `pt-BR`), English where it has none.")
            .Produces(200, contentType: "application/json");

        // under /account/ because the website's own pages use /competitions
        group.MapGet("/competitions", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.CompetitionsList(account, Lang(ctx)))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountCompetitions").WithSummary("The operator's competitions, with the player's own place")
            .WithDescription("`{competitions: [Competition]}`, the latest start first, without those before their `visible_from`. `Competition` is `{id, name, from, until, state, rule, prizes, own}`: `from` and `until` Unix seconds (`until` excluded), `state` `upcoming`, `running` or `ended`, "
                             + "`rule` `{species, species_name, client_species, coats: [{id, name}], gender: male|female|null, reserves: [{id, name}], weapons: {include: [W], exclude: [W]}, metric: score|weight|distance, order: highest|lowest, pick: {best: 1}|{sum: N}}` "
                             + "(an empty list: any; `W` `{category}` or `{id, name}`), `prizes` `[{place, em, gm, trophy}]` (`trophy` the picture slot or null), `own` the player's `{rank, value}` or null. Values: the score, kg or metres. "
                             + "Every hunter enters by himself: a harvest that fits the rule counts (docs/server.md, Competitions).")
            .Produces(200, contentType: "application/json");

        group.MapGet("/competitions/{id:long}", (long id, HttpContext ctx) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                return state.CompetitionDetails(id, account, int.TryParse(ctx.Request.Query["page"], out var p) ? p : 1, site, Lang(ctx)) is { } details
                    ? Json(200, details) : Refuse(404, "no_competition", "No such competition.");
            })
            .WithName("AccountCompetition").WithSummary("One competition and a page of its board")
            .WithDescription($"The `Competition` of `GET /account/competitions` with `{{page, pages, total, rows: [{{rank, handle, avatar, value, kill, ts}}]}}`, {State.CompetitionPageSize} rows a page (`kill` the hunter's best kill, `ts` the time his value was reached, "
                             + "Unix seconds). A tie goes to the earlier time, then to the lower account id. 404 `no_competition` for an id that is not in settings.json or is still before its `visible_from`.")
            .QueryParams(("page", "1 for the first"))
            .Produces(200, contentType: "application/json").Produces(404, contentType: "application/json");

        group.MapPost("/events", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                if (state.Locked) return Refuse(409, "locked", "This event can't be turned off.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                if (!form.TryGetValue("play", out var play) || play[0] is not ("1" or "0")) return Refuse(400, "invalid", "This needs play=1 or play=0.");
                state.Store.SetPlaysEvents(account, play[0] == "1");
                return Json(200, state.EventStatus(account));
            })
            .WithName("AccountEventsSet").WithSummary("Play seasonal events or not (form `play=1` or `play=0`)")
            .WithDescription("Stored for the account; the game's next connect carries no event for a player who turned it off (a running hunt keeps the event it started with). Answers like `GET /account/events`. 409 `locked`, nothing stored, while the event's `opt_out` is false.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/addons", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.AddonStatus(account))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountAddons").WithSummary("The add-on animals on offer and the player's switches")
            .WithDescription("`{addons: [{id, on}]}`: the add-ons of settings.json `addons` in the facts file's order (none on offer: an empty list) and the player's switch of each, on until he turns it off (docs/server.md#add-on-animals).")
            .Produces(200, contentType: "application/json");

        group.MapPost("/addons", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                if (!form.TryGetValue("id", out var id) || !state.OfferedAddons.Contains(id[0]) || !form.TryGetValue("on", out var on) || on[0] is not ("1" or "0"))
                    return Refuse(400, "invalid", "This needs id=<an add-on on offer> and on=1 or on=0.");
                state.Store.SetAddonOn(account, id[0], on[0] == "1");
                return Json(200, state.AddonStatus(account));
            })
            .WithName("AccountAddonsSet").WithSummary("Switch an add-on animal on or off (form `id=<add-on>` and `on=1` or `on=0`)")
            .WithDescription("Stored for the account; it counts from the next start of the game, and in multiplayer the host's choice counts. Answers like `GET /account/addons`. 400 `invalid`, nothing stored, for an id that is unknown or not on offer.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/trophy-feed", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, new JsonObject { ["post"] = state.Store.TrophyFeedOn(account) })
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountTrophyFeed").WithSummary("Whether the player's notable trophy shots are posted to Discord")
            .WithDescription("`{post}`: true until the player turned the trophy feed off (docs/server.md, Trophy feed).")
            .Produces(200, contentType: "application/json");

        group.MapPost("/trophy-feed", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                if (!form.TryGetValue("post", out var post) || post[0] is not ("1" or "0")) return Refuse(400, "invalid", "This needs post=1 or post=0.");
                state.Store.SetTrophyFeed(account, post[0] == "1");
                return Json(200, new JsonObject { ["post"] = state.Store.TrophyFeedOn(account) });
            })
            .WithName("AccountTrophyFeedSet").WithSummary("Post the player's notable trophy shots to Discord or not (form `post=1` or `post=0`)")
            .WithDescription("Stored for the account; turning it off stops later posts and deletes none (a picture deleted from the gallery deletes its post). Answers like `GET /account/trophy-feed`.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/settings", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync(), keepBlank: true);
                var imperial = form.TryGetValue("use_imperial", out var units) ? units[0] : null;
                var zone = form.TryGetValue("time_zone", out var tz) ? tz[0] : null;
                var dateFormat = form.TryGetValue("date_format", out var df) ? df[0] : null;
                var timeFormat = form.TryGetValue("time_format", out var tf) ? tf[0] : null;
                if (imperial is null && zone is null && dateFormat is null && timeFormat is null || imperial is not (null or "1" or "0") || zone is not null && !Store.ValidTimeZone(zone)
                    || dateFormat is not null && !Store.DateFormats.Contains(dateFormat) || timeFormat is not null && !Store.TimeFormats.Contains(timeFormat))
                    return Refuse(400, "invalid", "This needs use_imperial=1 or use_imperial=0, and/or time_zone=<a tz database name, or empty for the browser's>, and/or date_format=<yyyy-MM-dd, dd/MM/yyyy or MM/dd/yyyy>, and/or time_format=<HH:mm or h:mm tt>.");
                if (imperial is not null) state.Store.SetUsesImperial(account, imperial == "1");
                if (zone is not null) state.Store.SetTimeZone(account, zone);
                if (dateFormat is not null) state.Store.SetDateFormat(account, dateFormat);
                if (timeFormat is not null) state.Store.SetTimeFormat(account, timeFormat);
                return Json(200, new JsonObject { ["use_imperial"] = state.Store.UsesImperial(account), ["time_zone"] = state.Store.TimeZoneOf(account), ["date_format"] = state.Store.DateFormatOf(account), ["time_format"] = state.Store.TimeFormatOf(account) });
            })
            .WithName("AccountSettings").WithSummary("Imperial units or metric (form `use_imperial=1` or `use_imperial=0`), the time zone of the pages' times (form `time_zone=Europe/Paris`, empty for the browser's) and how the pages write a date (form `date_format=dd/MM/yyyy`) and a time (form `time_format=h:mm tt`); any of them")
            .WithDescription("Stored with the account, so it follows the player to another PC. The game's next connect carries `account.use_imperial` (1 or 0: it shows yards and pounds when non-zero), and `GET /auth/me` says it as `imperial`, the time zone as `timeZone` (empty: the browser's) and the date format as `dateFormat` (`yyyy-MM-dd`, `dd/MM/yyyy` or `MM/dd/yyyy`; the first until one is chosen) and the time format as `timeFormat` (`HH:mm` or `h:mm tt`, the first until one is chosen). Answers `{use_imperial, time_zone, date_format, time_format}`.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/harvest-card", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.Store.HarvestCardOf(account).ToJson())
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountHarvestCard").WithSummary("The player's harvest card settings")
            .WithDescription("`{fields, place, colors: {bg, fg, accent}, opacity, size, mark}` (docs/server.md, Harvest card): the default card until the player saved one.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/harvest-card", async (HttpContext ctx) =>
            {
                NoBody(ctx);  // a refused body is never buffered for the log
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                // the 2000-character card with every character escaped, and its name: the limit comes before the body is read, and a chunked body stops there too
                if (Oversized(ctx, 8192)) return Refuse(413, "too_large", "Too large.");
                string text;
                try { text = await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync(); }
                catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) { return Refuse(413, "too_large", "Too large."); }
                var form = Py.ParseQs(text, keepBlank: true);
                if (form.TryGetValue("reset", out var reset) && reset[0] == "1") state.Store.SetHarvestCard(account, null);
                else if (form.TryGetValue("card", out var card) && HarvestCardSettings.Parse(card[0]) is { } settings) state.Store.SetHarvestCard(account, settings);
                else if (form.TryGetValue("card", out var old) && HarvestCardSettings.Parse(old[0], stored: true) is not null) return Refuse(400, "invalid", "This card is in the old format (a corner or band name for place, a name for size): update the app or reload the page.");
                else return Refuse(400, "invalid", "This needs card=<the settings as JSON>, or reset=1.");
                state.DropCardCopies(account);  // the share links' server-drawn cards (#1962) were drawn from the old settings
                return Json(200, state.Store.HarvestCardOf(account).ToJson());
            })
            .WithName("AccountHarvestCardSet").WithSummary("Save the harvest card (form `card`: the settings as JSON) or go back to the default one (form `reset=1`)")
            .WithDescription("`card` is `{fields, place, x, y, layout, colors: {bg, fg, accent}, opacity, size, gap, pad, radius, shadow, bare, accented, mark}` (`x`, `y`, `layout`, `gap`, `pad`, `radius`, `shadow`, `bare` and `accented` may be left out, as today's card) with exactly these keys: `fields` the shown fields in their order (any of `species`, `score`, `weapon`, `distance`, `organs`, `shooter`, `reserve`, `date`, `weight`, none twice), "
                             + "`place` (`free` at `x`, `y` 0 to 1, or `band` at `y`), `layout` (`column`, `lines`, `line`), `colors` each `#rrggbb`, `opacity` 0 to 1, `size` 0.01 to 0.05 of the picture's width, `gap` and `pad` 0 to 3, `radius` 0 to 2, `shadow`, `bare` and `accented` (lists of fields), `mark` true or false. The old names (a corner or `top-band`/`bottom-band` for `place`, `small`/`medium`/`large` for `size`) are read from a stored card only: saved, they are 400 `invalid`. Anything else is 400 `invalid` and nothing is stored; a body over 8 KB (by its length, or while it is read when chunked) is 413 `too_large`, unread. Answers like `GET /account/harvest-card`.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/rename", (HttpContext ctx) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var days = state.RenameCooldownDays;
                var next = state.Store.LastSelfRename(account) is { } last && last + days * 86400L is var at && at > (long)state.Clock() ? at : (long?)null;
                return Json(200, new JsonObject
                {
                    ["handle"] = state.Store.HandleOf(account), ["cooldownDays"] = days, ["nextAt"] = next, ["blocked"] = state.RenameBlock(account),
                    ["formerly"] = state.Store.FormerHandle(account, (long)state.Clock(), days),
                });
            })
            .WithName("AccountRenameState").WithSummary("Whether the player can rename himself, and when")
            .WithDescription("`{handle, cooldownDays, nextAt, blocked, formerly}`: the account's handle, the setting `rename_cooldown_days`, when the next rename of his own is possible (unix seconds; null: now; his first rename is free), why none is possible now "
                             + "(`banned`, `hunt`: a hunt of his is open, `claim`: his archive claim waits for the operator; null: nothing blocks it) and the handle he left less than `cooldownDays` days ago (still reserved for him; null: none).")
            .Produces(200, contentType: "application/json");

        group.MapPost("/rename", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                if (!form.TryGetValue("handle", out var handle) || form.TryGetValue("check", out var check) && check[0] is not ("1" or "0"))
                    return Refuse(400, "invalid", "This needs handle=<the new name> and, to only check it, check=1.");
                var apply = !form.TryGetValue("check", out check) || check[0] != "1";
                if (!state.RenameAllowed(account)) return Json(429, new JsonObject { ["status"] = "rate_limited" });
                var old = state.Store.HandleOf(account);
                var (status, until) = Handles.Own(state, account, handle[0], apply, claims);
                if (status != "ok") return Json(status == "invalid" ? 400 : 409, new JsonObject { ["status"] = status, ["until"] = status == "cooldown" ? until : (long?)null });
                if (apply) Console.WriteLine($"rename: account {account} {old} {(state.Store.AccountHeld(account) ? "waits to become" : "is now")} {handle[0].Trim()}");  // a held account's rename waits for the operator
                var days = state.RenameCooldownDays;
                return Json(200, new JsonObject { ["status"] = "ok", ["handle"] = handle[0].Trim(), ["applied"] = apply, ["nextAt"] = apply && days > 0 ? (long)state.Clock() + days * 86400L : (long?)null });
            })
            .WithName("AccountRename").WithSummary("Rename the player (form `handle=<new name>`; `check=1` only checks it)")
            .WithDescription("The new handle is checked as at sign-up (3 to 30 letters, digits, - or _, starting with a letter or a digit) and must be free in any case and not reserved for the player who left it less than `rename_cooldown_days` days ago. "
                             + "One rename of his own per `rename_cooldown_days` days (30), the first one free; no maximum. The old handle stays reserved for him for as many days, and the game's next connect, the boards, the friends lists and the Discord linked-role name (at the next sweep) carry the new one. "
                             + "200 `{status: ok, handle, applied, nextAt}` (`nextAt`: unix seconds the next rename is possible, null when checked only or without a cooldown); 400 `{status: invalid}` for a name that is not a handle; "
                             + "409 `{status, until}` with `same` (his handle already), `taken` (also a name another player left lately: a check never says a name was left), `cooldown` (`until`: unix seconds), `hunt` (a hunt of his is open), `banned` or `claim` (his archive claim waits for the operator); "
                             + "429 `{status: rate_limited}` past 60 checks or renames an hour; 401 `signed_out`.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/discord", (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                return Account(ctx) is { } account
                    ? Json(200, new JsonObject { ["first"] = state.Store.NoteDiscordInvite(account) })
                    : Refuse(401, "signed_out", "Sign in first.");
            })
            .WithName("AccountDiscord").WithSummary("Whether this is the first time the player is invited to the Discord")
            .WithDescription("`{first}`: true the first time for the account, false every time after (stored with the account). The website and the launcher show their one-time Discord dialog when it is true.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/referral", (HttpContext ctx) =>
                Account(ctx) is { } account ? Json(200, state.ReferralStatus(account, site)) : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountReferral").WithSummary("The account's referral code and its recruits' progress")
            .WithDescription("`code` (8 characters of A-Z and 2-9, stable) and `link` (`/join/<code>` on the website); `canEnter` and `enterUntil` (unix seconds; null when `canEnter` is false): whether a code may still be entered, once, "
                             + "at sign-up or within `enter_hours` (72) of the account's making, and for an account made before the feature, `existing_days` (31) after its release; `enteredCode` and `recruiter` (his handle) once entered, else null; "
                             + "`qualification` `{hours, score}`: the hours played here and hunterscore gained since the code was entered that make a recruit count; `recruits` `[{handle, hours, score, qualified, qualifiedAt, discordLinked, paid}]` "
                             + "(`hours` and `score` since his entry; not qualified first, the closest to qualifying first, then the qualified, the latest first; `paid`: counted for the tiers, a recruit over the weekly cap, or held, stays qualified and unpaid until a later check counts him; one on the recruiter's device when he qualified is never counted); "
                             + "`qualifiedCount` and `countedCount` (the qualified recruits, and those counted: under the weekly cap, not on the same device or held; the tiers follow the latter); `tiers` `[{recruits, reward, reached}]` (reached by the counted recruits); `discord` `{linkedCount, milestones: [{recruits, reward, reached}]}` (counted recruits who linked Discord); `recruitReward`: what a recruit gets when he enters a code. "
                             + "A reward is `{gm, em, items: [{id, name, count}]}`, null while the operator has not set one (to be announced). The recruits are brought up to date first. 401 `signed_out`.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/referral/code", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                string? code;
                try { code = (JsonNode.Parse(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync()) as JsonObject)?["code"]?.GetValue<string>(); }
                catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { code = null; }
                if (code is null) return Refuse(400, "invalid", "This needs a JSON body {\"code\": \"ABCD2345\"}.");
                if (WriteLimited(state, account, State.Write.Reward) is { } limited) return limited;
                var address = ctx.Items[Req.IpKey] as string;
                var (status, recruiter, reward) = state.EnterReferralCode(account, code, Lang(ctx), address);
                if (status == "wait") return TooMany("Too many requests: wait a minute.", state.ReferralCodeRetryAfter(account, address));
                return status == "ok"
                    ? Json(200, new JsonObject { ["status"] = "ok", ["recruiter"] = recruiter, ["reward"] = state.RewardJson(reward) })
                    : Json(409, new JsonObject { ["status"] = status });
            })
            .WithName("AccountReferralCode").WithSummary("Enter a referral code (JSON `{code}`)")
            .WithDescription("Once per account, never changed. The code is read without case, spaces and dashes. Answers `{status: ok, recruiter, reward}` (the recruiter's handle; `reward` the recruit reward paid at once, null when none is set; its `gm` includes the price of items paid in gm$ instead, listed in `instead`; the game gets it with its next heartbeat or connect), "
                             + "or 409 `{status}` with `unknown` (no such code), `own` (his own), `already` (he entered one), `expired` (the window closed) or `banned` (the code's owner is banned); 400 `invalid` for another body; 401 `signed_out`; "
                             + "429 `rate_limited` with `Retry-After` after 5 refused codes in an hour of the account or 20 of its address.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/daily-links", (HttpContext ctx) =>
                Account(ctx) is { } account ? Json(200, state.DailyLinksStatus(account)) : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountDailyLinks").WithSummary("The operator's links with a daily reward, and which the account claimed today")
            .WithDescription("`links` `[{key, label, url, reward, claimed}]` (the `daily_links` setting in force, in its order; `reward` `{gm, em, items: [{id, name, count}]}`; `claimed`: this account claimed it today, UTC) and `resetAt` (unix seconds, the next 00:00 UTC). "
                             + "An empty `links` when the operator has set none. 401 `signed_out`.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/daily-links/claim", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                string? key;
                try { key = (JsonNode.Parse(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync()) as JsonObject)?["key"]?.GetValue<string>(); }
                catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { key = null; }
                if (key is null) return Refuse(400, "invalid", "This needs a JSON body {\"key\": \"profile\"}.");
                if (WriteLimited(state, account, State.Write.Reward) is { } limited) return limited;
                return state.ClaimDailyLink(account, key) is { } url ? Json(200, new JsonObject { ["url"] = url }) : Refuse(404, "unknown", "No such link.");
            })
            .WithName("AccountDailyLinksClaim").WithSummary("Claim a link's daily reward (JSON `{key}`)")
            .WithDescription("Pays the link's reward once per account, link and UTC day (a claim made twice, also at once, pays once) as a wallet row \"Daily reward\" with no bonus, and answers `{url}`, the link's address, whether it paid or not; the game gets the wallet update with its next heartbeat. "
                             + "404 `unknown` for a key that is not in the setting; 400 `invalid` for another body; 401 `signed_out`.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/restore-offer", (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                return Account(ctx) is { } account
                    ? Json(200, new JsonObject { ["first"] = state.Store.NoteRestoreOffer(account) })
                    : Refuse(401, "signed_out", "Sign in first.");
            })
            .WithName("AccountRestoreOffer").WithSummary("Whether to offer the player the restore page now")
            .WithDescription("`{first}`: true the first time for the account, false every time after (stored with the account), and false when the account has restored a backup zip or has an upload waiting (an archive claim does not stop it: the player may have more in a zip). The website and the launcher show their one-time \"Do you have a backup?\" dialog when it is true.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/friends", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.WebFriends(account, site))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountFriends").WithSummary("The player's friends, the players who asked to be friends and those the player asked")
            .WithDescription("`{friends, requests, pending}`, each a list of `{handle, online, avatar}` by handle (upper case, ordinal), `online` only true for friends; `avatar` as in `GET /hunters/<handle>` (docs/server.md#avatars).")
            .Produces(200, contentType: "application/json");

        group.MapGet("/bans", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.WebBans(account, site))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountBans").WithSummary("The players the player banned from its multiplayer games")
            .WithDescription("`{bans: [{handle, avatar, ts}]}`, the latest first; `ts` Unix seconds, `avatar` as in `GET /hunters/<handle>` (docs/server.md#avatars). The in-game Ban button adds to it (`User/ban_player`).")
            .Produces(200, contentType: "application/json");

        group.MapPost("/bans/unban", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                return form.TryGetValue("handle", out var h) && state.WebUnban(account, h[0])
                    ? Json(200, new JsonObject { ["status"] = "ok" })
                    : Refuse(404, "invalid", "You have not banned this player.");
            })
            .WithName("AccountUnban").WithSummary("Lift the player's ban of another player from its games (form `handle`)")
            .WithDescription("`{status: ok}`; 404 `invalid` for a handle the player has not banned (another player's ban cannot be lifted).")
            .Produces(200, contentType: "application/json");

        // the sessions of the account (#1761, docs/server/sign-in.md#session-guard): the player sees where he is signed in and ends any of them, or all of them and every game token with them
        group.MapGet("/devices", (HttpContext ctx) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var mine = SignIn.CookieOf(ctx.Request.Headers.Cookie.ToString(), SignIn.SessionCookie) is { } cookie ? Store.Hash(cookie)[..16] : null;
                return Json(200, new JsonObject
                {
                    ["devices"] = new JsonArray([.. state.Store.DevicesOf(account).Select(d => (JsonNode?)new JsonObject
                    {
                        ["id"] = d.Id, ["kind"] = d.Kind ?? "", ["label"] = d.Label, ["lang"] = d.Lang, ["first"] = d.First, ["last"] = d.Last, ["current"] = d.Id == mine, ["launcher"] = d.Launcher,
                    })]),
                });
            })
            .WithName("AccountDevices").WithSummary("Where the player is signed in: the cookie sessions of the account, the latest use first")
            .WithDescription("`{devices: [{id, kind, label, lang, first, last, current, launcher}]}`: `kind` is `web` (the website), `app` (the launcher or another app; `launcher` says it is the launcher), `link` (the launcher's old start page) or empty (a sign-in made before the list); `label` the browser (`Firefox 133 · Windows`) or the launcher's version, null when not known yet; `lang` the browser's first language; `first` and `last` Unix seconds (an empty `kind` has them approximated from its expiry); `current` the session that asked. Game tokens are not listed.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/devices/revoke", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                var mine = SignIn.CookieOf(ctx.Request.Headers.Cookie.ToString(), SignIn.SessionCookie) is { } cookie ? Store.Hash(cookie)[..16] : null;
                return form.TryGetValue("id", out var id) && state.Store.RevokeDevice(account, id[0])
                    ? Json(200, new JsonObject { ["status"] = "ok" }, id[0] == mine ? new[] { SignIn.ClearSession } : [])
                    : Refuse(404, "invalid", "This is not a sign-in of yours.");
            })
            .WithName("AccountDeviceRevoke").WithSummary("End one of the player's sessions (form `id`, as `GET /account/devices` lists it)")
            .WithDescription("`{status: ok}`; 404 `invalid` for an id that is none of the player's sessions. Ending the session the request came with signs it out (the cookie is cleared). Game tokens stay.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/devices/signout-all", (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                return Json(200, new JsonObject { ["status"] = "ok", ["sessions"] = state.Store.SignOutEverywhere(account) }, SignIn.ClearSession);
            })
            .WithName("AccountSignOutEverywhere").WithSummary("Sign out everywhere: every cookie session and every game token of the player")
            .WithDescription("`{status: ok, sessions}`: the sessions ended, this one included (the cookie is cleared). A game that is running fails its next request, and the player starts it again from the launcher after signing in.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/friends/search", (HttpContext ctx) =>
            {
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var text = ctx.Request.Query["text"].ToString();
                if (text.Trim().Length >= State.FriendSearchMin && !state.SearchAllowed(account))
                    return Refuse(429, "rate_limited", $"At most {State.SearchesPerHour} searches an hour: try again later.");
                return Json(200, state.WebFriendSearch(account, text, site));
            })
            .WithName("AccountFriendSearch").WithSummary("Players whose handle contains the text (query `text`, at least 3 characters)")
            .WithDescription($"`{{hunters: [{{handle, online, avatar}}]}}`, the exact handle first, then by handle, at most {State.FriendSearchLimit}; never the player itself; `online` only true for the player's friends. "
                             + $"A text under {State.FriendSearchMin} characters (spaces around it left out) finds nothing and is not counted; 429 `rate_limited` past {State.SearchesPerHour} searches an hour of the account.")
            .QueryParams(("text", "A part of the handle, any case, at least 3 characters"))
            .Produces(200, contentType: "application/json").Produces(429, contentType: "application/json");

        group.MapGet("/messages", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.WebConversations(account, site))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountMessages").WithSummary("The player's own conversations: the server's notices, the messages between friends and the restored ones of players who are here")
            .WithDescription("`{conversations: [{handle, preview, ts, unread, avatar, profile[, blocked]}]}`; `ts` is unix seconds; `avatar` is the partner's as in `GET /hunters/<handle>`, null for the server's notices; `blocked` is true for a player the player blocked. "
                             + "A restored conversation whose partner is not a player of this server (no account, no claimed profile) or is a `DeletedUser_` name is left out until it is (docs/server.md#messages).")
            .Produces(200, contentType: "application/json");

        group.MapGet("/avatars", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.AvatarChoices(account, site))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountAvatars").WithSummary("The player's avatar and the ones to choose from")
            .WithDescription("`{current, ids, locked, imported, ingame, ingame_ts, face, own}`: `current` the player's avatar as in `GET /hunters/<handle>` (null for none), `ids` the game's avatars the player can choose, in the order of its list (docs/server.md#avatars): the free ones and the store's once the player owns their item, "
                             + "`locked` the store avatars it cannot yet, `[{id, item, name}]` (`item` the store item that unlocks it), `imported` the link of the picture imported from the player's backup, null without one, "
                             + "`ingame` the link of the picture the player took in game (look at yourself, F2), null without one, and `ingame_ts` the time it was taken (Unix seconds; null without one), "
                             + "`face` the 3D head the game draws the player with (the id of the listed avatar of that number; null for an account with none), `own` true while the current picture is the imported or the in-game one.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/avatar", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                var id = form.TryGetValue("id", out var v) ? v[0] : "";
                try
                {
                    return (id is "imported" or "ingame" ? state.SetAvatar(account, null, id == "ingame") : long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var listed) && state.SetAvatar(account, listed))
                        ? Json(200, state.AvatarChoices(account, site))
                        : Refuse(404, "invalid", "This is none of the avatars you can choose.");
                }
                catch (AccountBusyException e) { return Refuse(429, "busy", e.Message); }
            })
            .WithName("AccountAvatar").WithSummary("Choose the player's avatar (form `id`: a game avatar's id, `imported` or `ingame`)")
            .WithDescription("The game sees it at its next start (`avatar_url`, `face`, `avatar`, `avatar_id`, and for a listed avatar `gender`; `imported` and `ingame` change only the picture and keep a `face` that is a 3D head of the account's gender). 200 like `GET /account/avatars`; 404 `invalid` for an id that is not in the game's list, a store avatar whose item the player does not own, or `imported` or `ingame` without such a picture. `429` `busy` while a restore or delete of the account is at work, or too many picture requests of the account wait.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/headers", (HttpContext ctx) => Account(ctx) is { } account
                ? Json(200, state.HeaderChoices(account))
                : Refuse(401, "signed_out", "Sign in first."))
            .WithName("AccountHeaders").WithSummary("The profile header pictures the player has unlocked and the one chosen")
            .WithDescription("`{current, pictures}`: `current` the file name the player chose (`exploration_3.png`; null while the profile keeps its default header), `pictures` the unlocked ones `[{file, title}]` (`title` the achievement category's, `Animals`, `Weapons`, `Exploration`, `Events`), by category (docs/server.md#header-pictures).")
            .Produces(200, contentType: "application/json");

        group.MapPost("/header", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync(), keepBlank: true);
                if (!form.TryGetValue("file", out var file)) return Refuse(400, "invalid", "This needs file=<a picture of GET /account/headers>, or file= for the default one.");
                return state.SetHeaderPicture(account, file[0])
                    ? Json(200, state.HeaderChoices(account))
                    : Refuse(404, "invalid", "This is none of the header pictures you have unlocked.");
            })
            .WithName("AccountHeader").WithSummary("Choose the profile header picture (form `file`: an unlocked picture's file name, or empty for the default one)")
            .WithDescription("The profile page of the website and the launcher, and the game's `/game/user/<id>/profile` (`background`), show it at once. 200 like `GET /account/headers`; 404 `invalid` for a file that is not among the unlocked pictures; 400 without `file`.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/messages/thread", (HttpContext ctx) => Account(ctx) is not { } account
                ? Refuse(401, "signed_out", "Sign in first.")
                : state.WebThread(account, ctx.Request.Query["handle"].ToString()) is { } thread
                    ? Json(200, thread)
                    : Refuse(404, "invalid", "This is none of your conversations."))
            .WithName("AccountMessagesThread").WithSummary("One of the player's conversations, newest message first (query `handle`)")
            .WithDescription("`{messages: [{mine, content, ts[, id]}]}`, read only (nothing is marked read: `POST /account/messages/read` does); `id` is there for a message the player received from a player (the one `POST /account/messages/report` takes); 404 `invalid` for a handle that is none of the conversations listed.")
            .QueryParams(("handle", "The conversation's handle, any case"))
            .Produces(200, contentType: "application/json");

        group.MapPost("/messages/read", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                return form.TryGetValue("handle", out var h) && state.WebThread(account, h[0], markRead: true) is not null
                    ? Json(200, new JsonObject { ["status"] = "ok" })
                    : Refuse(404, "invalid", "This is none of your conversations.");
            })
            .WithName("AccountMessagesRead").WithSummary("Mark one of the player's conversations read (form `handle`)")
            .WithDescription("The player opened it on the website or in the launcher: the server's notices and the messages a player sent are marked read, as the game's read does, so `unread_messages` follows; a restored conversation stays as saved. `{status: ok}`; 404 `invalid` for a handle that is none of the conversations.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/messages/send", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync(), keepBlank: true);
                return state.SendMessage(account, form.TryGetValue("handle", out var h) ? h[0] : "", form.TryGetValue("text", out var t) ? t[0] : "") switch
                {
                    State.SendResult.Ok => Json(200, new JsonObject { ["status"] = "ok" }),
                    State.SendResult.Empty => Refuse(400, "empty", "The message is empty."),
                    State.SendResult.TooLong => Refuse(400, "too_long", $"A message is at most {State.MessageMax} characters."),
                    State.SendResult.Self => Refuse(400, "self", "You cannot write to yourself."),
                    State.SendResult.NotFriend => Refuse(403, "not_friend", "You can only write to your friends."),
                    State.SendResult.Rate => Refuse(429, "rate_limited", $"At most {State.MessagesPerWindow} messages in {State.MessageWindowSeconds / 60} minutes: try again later."),
                    _ => Refuse(404, "no_user", "This is not another player of this server."),
                };
            })
            .WithName("AccountMessagesSend").WithSummary("Send a message to a friend (form `handle`, `text`)")
            .WithDescription($"Friends only; the text is trimmed and at most {State.MessageMax} characters. `{{status: ok}}`, also when the friend blocked the sender (nothing is delivered, the sender is not told). Refused with `status`: `empty` (400), `too_long` (400), `self` (400), "
                             + $"`no_user` (404, no such player), `not_friend` (403), `rate_limited` (429, more than {State.MessagesPerWindow} messages in {State.MessageWindowSeconds / 60} minutes; a try at a non-friend counts too). The message shows in the game's inbox (`Chat/conversations`).")
            .Produces(200, contentType: "application/json").Produces(429, contentType: "application/json");

        group.MapPost("/messages/block", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                return form.TryGetValue("handle", out var h) && state.BlockSender(account, h[0], !form.TryGetValue("on", out var on) || on[0] != "0")
                    ? Json(200, new JsonObject { ["status"] = "ok" })
                    : Refuse(404, "invalid", "This is not another player of this server.");
            })
            .WithName("AccountMessagesBlock").WithSummary("Block a player's messages, or lift the block (form `handle`, `on` = 0 to lift)")
            .WithDescription("What a blocked player sends is dropped: he is told nothing. The conversation stays and shows `blocked: true` in `GET /account/messages`. `{status: ok}`; 404 `invalid` for a handle that is not another player.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/messages/report", async (HttpContext ctx) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                return form.TryGetValue("id", out var id) && long.TryParse(id[0], NumberStyles.None, CultureInfo.InvariantCulture, out var message)
                        && state.ReportMessage(account, message, form.TryGetValue("reason", out var reason) ? reason[0] : null)
                    ? Json(200, new JsonObject { ["status"] = "ok" })
                    : Refuse(404, "invalid", "This is none of the messages you received.");
            })
            .WithName("AccountMessagesReport").WithSummary("Report a message the player received (form `id`: the `id` of the message in `GET /account/messages/thread`; optional `reason`)")
            .WithDescription("The text is kept for the operator (`review messages`), once per message, with `reason`: `spam`, `abuse`, `threat` or `other` (absent or any other value: none). `{status: ok}`; 404 `invalid` for an id that is not a message the player received.")
            .Produces(200, contentType: "application/json");

        foreach (var (path, name, add) in new[] { ("/friends/add", "AccountFriendAdd", true), ("/friends/remove", "AccountFriendRemove", false) })
            group.MapPost(path, async (HttpContext ctx) =>
                {
                    if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                    if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                    var form = Py.ParseQs(await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync());
                    return form.TryGetValue("handle", out var h) && state.WebFriend(account, h[0], add)
                        ? Json(200, new JsonObject { ["status"] = "ok" })
                        : Refuse(404, "invalid", "This is not another player of this server.");
                })
                .WithName(name).WithSummary(add ? "Ask a player to be friends, or accept their request (form `handle`)" : "Decline or cancel a request, or remove a friend (form `handle`)")
                .WithDescription("`{status: ok}`; 404 `invalid` for the player's own handle or one that has no account here.")
                .Produces(200, contentType: "application/json");

        group.MapGet("/missions", (HttpContext ctx) => Account(ctx) is not { } account
                ? Refuse(401, "signed_out", "Sign in first.")
                : state.WebMissions(account, Lang(ctx)) is { } missions ? Json(200, missions) : Refuse(404, "invalid", "This server has no missions."))
            .WithName("AccountMissions").WithSummary("The player's own missions page")
            .WithDescription("`{missions: [{id, title, desc, state: active|available|completed|locked, objectives, objectives_done, reward, reserve, species, weapon}], groups: [{id, title, desc, favourite, missions}], completed, "
                             + "auto_mission_activate, activate_only_favourite, hide_completed_favourite}`; an active mission with an open counted objective also has `objective_counts` (per objective `{count, target}` or null); 404 `invalid` when the catalogue has no missions. Optional query `lang` (`fr`, `pt-BR`): the titles, descriptions and objectives in that language, English where it has none (docs/server.md, Mission texts).")
            .Produces(200, contentType: "application/json");

        group.MapPost("/missions/{call}", async (HttpContext ctx, string call) =>
            {
                if (!OwnPost(ctx)) return Refuse(400, "invalid", "This request is not from a page of this server.");
                if (Account(ctx) is not { } account) return Refuse(401, "signed_out", "Sign in first.");
                if (!MissionCalls.Contains(call)) return Refuse(404, "invalid", "This is not a missions call.");
                if (WriteLimited(state, account, State.Write.Mission) is { } limited) return limited;
                using var body = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(body);
                return state.MissionCall(account, call, body.ToArray()) switch
                {
                    true => Json(200, new JsonObject { ["status"] = "ok" }),
                    false => Refuse(409, "refused", "This mission is not available, or this is not a group."),
                    null => Refuse(404, "invalid", "This server has no missions."),
                };
            })
            .WithName("AccountMissionCall").WithSummary("One of the missions page's writes: activate, activate_all_available, update_automatic_activation, update_activate_only_favourite, update_hide_completed_favourite, update_favourite")
            .WithDescription("The form is the one `POST /v1/Mission/<call>` takes without the token (`mission_id`, the switch's own name, `group_id` and `is_favourite`); `{status: ok}`, 409 `refused` for a mission that is not available or a group id that is no number.")
            .Produces(200, contentType: "application/json");

        group.MapGet("/missions/daily", (HttpContext ctx) => Account(ctx) is not { } account
                ? Refuse(401, "signed_out", "Sign in first.")
                : state.WebDaily(account, Lang(ctx)) is { } daily ? Json(200, daily) : Refuse(404, "invalid", "This server has no daily missions."))
            .WithName("AccountDailyMissions").WithSummary("The player's own daily missions page")
            .WithDescription("`{today, ends_in, frozen, broken, days: [{number, stars, gms}], missions: [{title, desc, objectives, objectives_done, reserve, rewards, done}]}`: the 7 days of the streak's block and the mission of each (empty for a day "
                             + "without one), today's with `objective_counts` (per objective `{count, target}` or null) while a counted objective is open; 404 `invalid` when the server has no daily missions. Optional query `lang`: the texts in that language (`fr`, `pt-BR`), English where it has none.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/missions/daily/activate", (HttpContext ctx) => !OwnPost(ctx) ? Refuse(400, "invalid", "This request is not from a page of this server.")
                : Account(ctx) is not { } account ? Refuse(401, "signed_out", "Sign in first.")
                : WriteLimited(state, account, State.Write.Mission) is { } limited ? limited
                : state.DailyActivate(account) is true ? Json(200, new JsonObject { ["status"] = "ok" }) : Refuse(404, "invalid", "This server has no daily missions."))
            .WithName("AccountDailyActivate").WithSummary("Start the daily mission streak, as Daily_Mission/activate_user_progress")
            .WithDescription("`{status: ok}`: a streak frozen after a break becomes active at day 1 today (any other streak starts by itself); 404 `invalid` when the server has no daily missions.")
            .Produces(200, contentType: "application/json");

        group.MapPost("/missions/daily/resume", (HttpContext ctx) => !OwnPost(ctx) ? Refuse(400, "invalid", "This request is not from a page of this server.")
                : Account(ctx) is not { } account ? Refuse(401, "signed_out", "Sign in first.")
                : WriteLimited(state, account, State.Write.Mission) is { } limited ? limited
                : state.DailyResume(account) is not { } resumed ? Refuse(404, "invalid", "This server has no daily missions.")
                : resumed ? Json(200, new JsonObject { ["status"] = "ok" }) : Refuse(409, "refused", "The streak is not broken, or you own no Resume Streak card."))
            .WithName("AccountDailyResume").WithSummary("Resume the broken daily mission streak with a Resume Streak card (the game's Inventory/activate of item 1051)")
            .WithDescription("`{status: ok}`: one card is used up and the streak goes on at the day after the last one it reached, today; 409 `refused` (nothing used) when the streak is not broken or no card is owned; 404 `invalid` when the server has no daily missions.")
            .Produces(200, contentType: "application/json");
    }

    static readonly string[] MissionCalls = ["activate", "activate_all_available", "update_automatic_activation", "update_activate_only_favourite", "update_hide_completed_favourite", "update_favourite"];

    const string TooLarge = "This request is too large: a request is at most 90 MiB, and a larger zip is sent in parts.";
    const string ZipBusy = "A gallery download of yours is still being made, or the server is busy. Try again in a minute.";
    const string Busy = "An upload of yours is still being processed, or the server is busy. Try again in a minute.";
}
