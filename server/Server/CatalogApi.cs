// The store's catalogue on the website's host, the same for everyone: the store, its items and the open games for a signed-in player (the session cookie), the reserves
// for anyone. The website's server calls it over SERVER_URL, the launcher on the public domain, so the reverse proxy routes /catalog/ here. Online only.
using System.Text.Json.Nodes;
using static Resurgence.Server.Replay;

namespace Resurgence.Server;

public static class CatalogApi
{
    /// <summary>The header that carries the password of a game to <c>GET /catalog/games/&lt;id&gt;/placed</c>, percent-encoded.</summary>
    public const string GamePassword = "X-Game-Password";

    static Reply Json(int status, JsonNode body) =>
        new(status, [("Content-Type", "application/json"), ("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff")], Py.DumpBytes(body), "catalog");

    public static void MapCatalog(this WebApplication app, Game game)
    {
        var state = game.State!;
        if (!state.Online) return;
        var group = app.MapGroup("/catalog").RequireHost(game.Web).WithGroupName("game").WithTags("Catalogue (web_host)");
        // the store is for signed-in players only (docs/server.md#the-store-catalogue)
        async ValueTask<object?> SignedIn(EndpointFilterInvocationContext f, EndpointFilterDelegate next) =>
            SignIn.Session(state.Store, f.HttpContext.Request.Headers.Cookie.ToString()) is null ? Json(401, new JsonObject { ["status"] = "signed_out", ["message"] = "Sign in first." }) : await next(f);
        group.MapGet("/store", (HttpContext ctx) => state.StoreCatalogue(AccountApi.Lang(ctx)) is var c && c["items"]!.AsArray().Count > 0
                ? Json(200, c)
                : Json(404, new JsonObject { ["error"] = "no catalogue" }))
            .WithName("StoreCatalogue").WithSummary("The store: categories, items with today's price, bundles")
            .WithDescription("`{categories: [{key, name, children: [{key, name}]}], items: [{id, name, variant, description, category, ems, was, gms, gwas, sale, buyable, unlimited, fuel, limit}], bundles: [{id, name, description, price, was, gms, gwas, sale, buyable, items: [{id, name}]}]}` from the application catalogue the server loaded (docs/server.md, Starting data); `ems` is today's em$ price and `was` the em$ price before a sale (null when the em$ price is not on sale); `gms` is today's gm$ price and `gwas` the gm$ price before a sale (null without one), 0 for none; `sale` is null or `{name, percent, until}` of the sale that applies, the larger discount when two do (`until` an ISO time: the end of the sale's current period), from the operator's `store_sales` (docs/server.md#store-sales); a bundle has `price` (today's, em$ only), `was` and `sale` likewise, before what a player owns takes more off (`GET /account/bundles`); `buyable` is what `POST /account/buy` sells (for em$ when `ems` is above 0, for gm$ when `gms` is); `unlimited` is true for an ammunition while the server's `unlimited_ammo` is on: it is not sold (`buyable` false) because every player has all of it; `fuel` is true for the three fuel items (953, 954 and 955) while `unlimited_fuel` is on: not sold either; `limit` is the most copies a player owns of the item (0 for no limit, docs/server.md#ownership-limits). A bundle made only of ammunition while `unlimited_ammo` is on, and one that lists a fuel while `unlimited_fuel` is on, is not listed; what a bundle costs the player is `GET /account/bundles`. 404 when the catalogue has no items. Optional query `lang` (`fr`, `pt-BR`): the names, variants and descriptions of the items and bundles in that language, English where it has none (docs/server.md#item-texts).")
            .Produces(200, contentType: "application/json").Produces(404, contentType: "application/json").Produces(401, contentType: "application/json").AddEndpointFilter(SignedIn);
        group.MapGet("/item/{id:int}", (int id, HttpContext ctx) => state.StoreItemPage(id, AccountApi.Lang(ctx)) is { } page ? Json(200, page) : Json(404, new JsonObject { ["error"] = "no item" }))
            .WithName("StoreItemPage").WithSummary("What a store item's page shows beyond the list: capacity cost, contents, what fits it and the permitted species")
            .WithDescription("`{capacity, contents, fits, ethics, eventEthics}` of an item `GET /catalog/store` lists: `capacity` is the catalogue's inventory weight divided by 1000, the number the store shows as the capacity cost (it has no unit; 0 for none); `contents` is `{count, name}` for an item the catalogue gives units (ten cartridges, a refill of uses) and null otherwise; "
                             + "`fits` is `[{title, key, items: [{id, name, variant}]}]`, the items that fit it under the title of their category and the store's key of it, the one `GET /catalog/store` names (a weapon: its sights and ammunition; an ammunition: its weapons); "
                             + "`ethics` is `{ammo: [{id, name, variant}], species: [{id, name, permitted: [bool]}]}` for a weapon (its ammunition) and for an ammunition (itself), null for another item: one flag per ammunition and species, by the rule the server judges a normal animal's kill by (docs/server.md, Scoring and paying a harvest); `eventEthics` is the same for the event's animals (its creatures and the species with a possessed version), by the event's list, while an event runs or for an item the event owns, else null. Neither depends on the player. 404 for an item the store does not show. Optional query `lang`: the names and variants of the items it lists in that language, English where it has none.")
            .Produces(200, contentType: "application/json").Produces(404, contentType: "application/json").Produces(401, contentType: "application/json").AddEndpointFilter(SignedIn);
        group.MapGet("/mission-items", (HttpContext ctx) => state.WebMissionItems(AccountApi.Lang(ctx)) is { } items ? Json(200, items) : Json(404, new JsonObject { ["error"] = "no missions" }))
            .WithName("MissionItems").WithSummary("The missions, their packs and the items they ask for, with the store's prices")
            .WithDescription("`{packs: [{id, title, missions: [ids]}], missions: [{id, title, gms, ems, reserves: [names], objectives: [{id, title, reserves: [names], species, needs: [{kind, ids}]}]}], items: [{id, name, group, variant, kind, ems, gms, buyable, unlimited}], until}`: the mission packs in the catalogue's order with their missions in the pack's order, every regular mission, and an event's own while that event runs (in a pack of its own, with a negative `id`, when the catalogue puts it in none), with its objectives (an event's mission also has `until`, the event's end: a page left open drops it then), and per objective the items it needs: `kind` is `weapon`, `ammo` or `sight` and `ids` the store items of which one is needed (a weapon's finishes, an ammunition's variants); an objective that names no item, or only a class of weapons, has none. "
                             + "`items` lists every item a need names with today's store prices (`ems`, `gms`), whether the store sells it and whether `unlimited_ammo` makes it every player's. `group` is the item's English name, the same in every language (the finishes and variants of one `group` are one item to the player). `until` is when the earliest sale on a listed item ends (the prices change then) or, sooner, the running event whose mission is listed, null for neither: a client may keep the reply until then. Optional query `lang`: the titles and the items' names and variants in that language, English where it has none. 404 without missions.")
            .Produces(200, contentType: "application/json").Produces(404, contentType: "application/json").Produces(401, contentType: "application/json").AddEndpointFilter(SignedIn);
        group.MapGet("/permitted-ammo", (HttpContext ctx) => Json(200, state.PermittedAmmo(AccountApi.Lang(ctx))))
            .WithName("PermittedAmmo").WithSummary("The ammunition each animal permits, and the event's lists while an event runs")
            .WithDescription("`{ammo: [{id, name, variant, category, categoryName}], reserves: [{id, name, species: [ids]}], species: [{id, name, ammo: [ids]}], event: {name, title, species: [{id, name, ammo}]} | null}`: every ammunition the store shows with the key and title of its store sub-category, the species each reserve holds, the ammunition each normal animal permits, and while a seasonal event runs the lists of the animals it possesses and its creatures "
                             + "(docs/server.md, Scoring and paying a harvest): the rule the kills are judged by. Neither depends on the player. Optional query `lang`: the ammunition's names and variants in that language, English where it has none.")
            .Produces(200, contentType: "application/json").Produces(401, contentType: "application/json").AddEndpointFilter(SignedIn);
        group.MapGet("/reserves", () => state.LaunchCatalogue() is var c && c["reserves"]!.AsArray().Count > 0
                ? Json(200, c)
                : Json(404, new JsonObject { ["error"] = "no reserves" }))
            .WithName("LaunchCatalogue").WithSummary("The reserves with their starts and the tutorials, for the launcher's map")
            .WithDescription("`{reserves: [{id, name, starts: [{id, kind, name, x, y, description}]}], tutorials: [{id, name, reserve}]}` from the application catalogue the server loaded; `kind` is lodge, campsite, tower or interest, `id` the number `POST /auth/launch` takes as `lodge`, "
                             + "`description` (a lodge only, absent when the catalogue has none) the catalogue's text about the lodge, a few sentences about the area then its common prey and its ranges, with `<br/>`, `<b>` and `</b>` as its only markup; "
                             + "`x` and `y` percent (two decimals) of the reserve's map picture, from its left and top: world x to the right and z down over the square the facts file gives the reserve's map. 404 when the catalogue has no reserves.")
            .Produces(200, contentType: "application/json").Produces(404, contentType: "application/json");
        group.MapGet("/games", (HttpContext ctx) => Json(200, JsonNode.Parse(state.NetworkListReply(SignIn.Session(state.Store, ctx.Request.Headers.Cookie.ToString()), website: true, viewerIp: ctx.Items[Req.IpKey] as string))!))
            .WithName("GamesList").WithSummary("The open multiplayer sessions, for the website and the launcher")
            .WithDescription("What `GET /v1/Network/list` answers (docs/server.md, Multiplayer), on the website's host so that the reverse proxy reaches it: `[{id, name, handle, host, description, password, public, singleplayer, freeplayers, hs_min, hs_max, max_players, start_ts, clients_len, clients, reserve, language, event, joinable, why, event_differs, distance}]`, `[]` without a game. `language` is the language its host chose for it, a code of the launcher's 19 (`fr`, `pt-BR`), null for none (a game hosted without one). "
                             + "`joinable` is whether the signed-in caller may join the game now and `why` the reason it may not (`own`: the caller hosts it, `friends`: friends only and the host is not the caller's friend, `hunterscore`: the caller's hunterscore is outside the game's range, `starting`: the host's game has not finished starting, `network`: the host's connect came over IPv6, which the game cannot use, `password`: it has one, `full`), null when it may; "
                             + "they come from the same function as the join's refusal, so the two agree. Each client also has `mapX` and `mapY`, its position as percent (two decimals, kept within 0 to 100) of the reserve's map picture from the left and the top, as `GET /catalog/reserves` gives a start's, null until the host's heartbeat gave one; "
                             + "a game the caller may not join (`joinable` false: friends only, hunterscore, password, full ...) shows no position: `mapX`, `mapY`, `x`, `y` and `z` are null; a caller who may join it (a friend of the host) sees them. "
                             + "`event` is the id of the seasonal event the game runs (its host's decision, null for none) and `event_differs` whether that differs from what the caller's own single-player hunt on its reserve would get now (his setting, the event's window, the reserve); an older server sends neither. "
                             + "`distance` is how far the game's host is from the caller, from the approximate places of their two addresses in an offline IP database (the `geoip_file` setting): `short` (under 3,000 km), `medium` (3,000 km to under 7,000 km) or `long` (7,000 km and more); null when it is not known (a private address, no database, an address it lacks, the caller's own game); no address or place is sent, kept or logged; an older server sends none. "
                             + "For a signed-in player (the `hr_session` cookie): 401 `signed_out` without a session. The game's own `/v1/Network/list` cannot name its caller (no token, no cookie), sends `x`, `y` and `z` of 0 for the players of a friends-only or password game, and has neither `event` nor `event_differs`.")
            .Produces(200, contentType: "application/json").Produces(401, contentType: "application/json").AddEndpointFilter(SignedIn);
        group.MapGet("/games/{id:long}/placed", (long id, HttpContext ctx) =>
            {
                var password = ctx.Request.Headers[GamePassword].ToString();
                var (why, items) = state.GamePlaced(SignIn.Session(state.Store, ctx.Request.Headers.Cookie.ToString())!.Value, id,
                    password == "" ? null : Uri.UnescapeDataString(password));
                return items is not null ? Json(200, items) : Json(why == "gone" ? 404 : 403, new JsonObject { ["status"] = why == "gone" ? "gone" : "refused", ["why"] = why });
            })
            .WithName("GamePlaced").WithSummary("The host's placed tents, callers, blinds, stands, tripods, towers, climbing ropes and bait sites on an open game's reserve, for the join map")
            .WithDescription("`{items: [{id, reserve, kind, name, x, y}]}` as `GET /account/placed` gives the player's own, but the host's items in the game's reserve, only to a signed-in player the game would let in: the rule of `Launch/join` and of `joinable` in `GET /catalog/games`. "
                             + $"A game with a password needs it in the `{GamePassword}` header (percent-encoded; never in the address, which proxies log). 403 `{{status: refused, why}}` with the join's reason (`own`, `friends`, `hunterscore`, `starting`, `network`: the host's connection is not supported, `password` for none or a wrong one, `full`) and no items; 404 `{{status: gone}}` for a game that is not open; 401 `signed_out` without a session.")
            .Produces(200, contentType: "application/json").Produces(403, contentType: "application/json").Produces(404, contentType: "application/json").Produces(401, contentType: "application/json").AddEndpointFilter(SignedIn);
    }
}
