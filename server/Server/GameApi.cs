// The game hosts' API: one endpoint per path the player state answers, documented in the "game" OpenAPI document.
// Each handler checks the raw method and path itself (an exact path, or the pattern the routing contract had), like
// the contract it replaces, and returns null to fall through (Replay.Game.Fallback): a community server's
// empty reply (EmptyReplies), else the miss.
using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Resurgence.Server.Replay;

namespace Resurgence.Server;

public static class GameApi
{
    static readonly Regex Harvest = new(@"\A/game/user/harvest/(\d+)(/taxidermize)?\z", RegexOptions.ECMAScript);
    static readonly Regex HarvestCurrent = new(@"\A/v1/harvest/(\d+)(/taxidermize)\z", RegexOptions.ECMAScript);  // the current build's taxidermy: the web host's /v1 path, answered as the API host's
    static readonly Regex ScorePath = new(@"\A/user/[^/]+/score/\z", RegexOptions.ECMAScript);
    static readonly Regex Lodges = new(@"\A(?:/v1)?/game/user/(\d+)/lodges(?:/(\d+))?\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    static readonly Regex LodgeEdit = new(@"\A(?:/v1)?/game/user/lodges/(\d+)(/settings)?\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    static readonly Regex OwnLodges = new(@"\A(?:/v1)?/game/user/lodges\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    static readonly Regex LodgeCatalogue = new(@"\A(?:/v1)?/gameengine/trophylodge/(animal|skull|weapon|slot/animal|slot/weapon|lodge/\d+)\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    static readonly Regex TrophyList = new(@"\A(?:/v1)?/game/user/trophies\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    static readonly Regex TrophyEdit = new(@"\A(?:/v1)?/game/user/trophies/(\d+)\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    static readonly Regex Loadouts = new(@"\A(?:/v1)?/game/user/loadout(?:/(\d+))?\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    static readonly Regex UserProfile = new(@"\A(?:/v1)?/game/user/(\d+)/profile\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    static readonly Regex UserRanks = new(@"\A(?:/v1)?/game/user/(\d+)/ranks\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    static readonly byte[] IdleHeartbeat = "{\"updates\": [], \"err\": 0}"u8.ToArray();

    static readonly Regex ClientVersionText = new(@"\A[A-Za-z0-9._+-]{1,32}\z", RegexOptions.ECMAScript);

    /// <summary>The connect's `client_version` (the game sends a whole number, `{"client_version": 1, ...}`) as text, or a short text of letters, digits and `._+-` (the hunt keeps it, `expeditions.client_version`); null for a body that is no JSON object (a duplicate name at any depth or a wrong escape included), a missing key or anything else.</summary>
    internal static string? ClientVersion(byte[] body)
    {
        try
        {
            return (JsonNode.Parse(body, documentOptions: new() { AllowDuplicateProperties = false }) as JsonObject)?["client_version"] is { } v && (Py.IsInt(v) || Py.IsStr(v)) && Py.Str(v) is var text && ClientVersionText.IsMatch(text) ? text : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)  // a body that is no valid JSON, or a text the parser cannot decode (an unpaired surrogate escape, bytes that are no UTF-8)
        {
            return null;
        }
    }
    static readonly byte[] NoError = "{\"err\": 0}"u8.ToArray();

    public static void MapGame(this WebApplication app, Game game)
    {
        var s = game.State;
        var log = app.Services.GetRequiredService<RequestLog>();
        app.Map("/{**path}", Handle(game, r =>
            {
                if (s is not null && r.Host == game.CrashHost && NewBuild.Envelope.IsMatch(r.Path))  // any other path: 204, nothing kept
                    KeepCrashReports(s.Store, r);
                return new Reply(204, [], [], "sink");
            }))
           .RequireHost([.. game.Sinks]).ExcludeFromDescription();  // telemetry and crash reports

        var gs = Group(app, game.Gs, "Game server (gameserver_host)");
        gs.MapExactPost(game, HEARTBEAT, r => s != null
                ? Own(game, r, (a, under) => { if (WriteLimited(s, a, State.Write.Heartbeat) is { } limited) return limited; log.Seen(r, a); return new(200, Json(), s.HeartbeatReply(a, r.Body, r, under), "state"); })
                : new(200, Json(), IdleHeartbeat, "stub"))
          .WithName("Heartbeat").WithSummary("Store hunt events, return the queued updates")
          .WithDescription("Every 20–60 s during a hunt. Updates queued by earlier heartbeats come first (trophy score, items, "
                           + "balances, toasts); photo requests get their upload URL at once. Without player state: always "
                           + "`{\"updates\": [], \"err\": 0}`.")
          .Body<HeartbeatRequest>("application/json").Produces<HeartbeatReply>();
        // a tutorial's only event is 26, sent here, besides GET ping: it sends no heartbeat and no disconnect, so it never looks online and no disconnect closes it
        gs.MapExactPost(game, HEARTBEAT_SCENARIO, _ => new(200, Json(), NoError, "state"))
          .WithName("HeartbeatScenario").WithSummary("A tutorial's event (the scenario finished or quit)")
          .WithDescription("Always `{\"err\": 0}`; nothing is stored.").Produces<ErrReply>();
        gs.MapExactPost(game, DISCONNECT, r => s is null ? new(200, Json(), NoError, "stub") : Own(game, r, a =>
            {
                s.Disconnect(a, r.Body);
                return new(200, Json(), NoError, "state");
            }))
          .WithName("Disconnect").WithSummary("End the hunt")
          .WithDescription("Closes the open expedition with the session's `distance_travelled`.")
          .Body<DisconnectRequest>("application/json").Produces<ErrReply>();
        if (s != null)
        {
            gs.MapExactPost(game, CONNECT, r => Own(game, r, a =>
                {
                    s.Ips.Seen(a, r.Ip);
                    log.Seen(r, a);
                    if (s.RefuseUnreportedJoin(a, r.Header("X-Hun-Session"))) return Denied(game, r);  // a joiner that declared the content and did not report it
                    return new(200, Json(), s.ConnectReply(a, r.Header("X-Hun-Session"), r.Ip, r.DirectHost is null ? "kit" : "direct", r.Country, r.Asn, ClientVersion(r.Body), s.Store.InRange(WithJsonToken(r))), "state");
                }))
              .WithName("Connect").WithSummary("Start a hunt session")
              .WithDescription("The connect template (the install's sample) with the saved inventory, wallet, skills and the open expedition "
                               + "(opened here after a direct launch); `populations` and `species_ammo` of the last launched "
                               + "reserve (from the `ethical` list, which is the facts file's permitted ammunition, `species_rules`), and `ingame_event` null, except for a player who plays the seasonal event "
                               + "that runs now (settings `event`), whose reply carries it with its content on its reserves; the `ethical` of a hunt whose first connect had that content "
                               + "carries the event's permitted ammunition (facts `events.<name>.ethical`) to the hunt's end, also after the event ends, and its kills are judged by it. "
                               + "A player who joined a multiplayer game gets the event of the game's host instead (his own setting does not count): the event content of his reply and his hunt's event follow the host's hunt. Queues the server notice toast. "
                               + "The request's address is kept for the account (`account_ips`, docs/server.md#network-logs); one inside a banned address range (`admin ban-ip`) gets the expired-token reply a banned account gets.")
              .Body<ConnectRequest>("application/json").Produces(200, contentType: "application/json");
            gs.MapExactPost(game, State.UPLOAD_PATH, r => Own(game, r, a =>
                {
                    var (status, body) = s.UploadReply(a, r.Query, r.Body);
                    return new(status, [("Content-Type", "application/json; charset=UTF-8")], body, "state") { HeldFor = status == 429 ? a : null };
                }), (State.PhotoMaxBytes, "{\"error\": {\"code\": 413, \"message\": \"Payload too large\"}}"u8.ToArray()), waitsWhileBusy: true)
              .WithName("UploadPhoto").WithSummary("Upload a requested photo (GCS resumable-upload shape)")
              .WithDescription("Target of the `update: 11` URL a heartbeat photo request (event 4) gets. Stores the JPEG in "
                               + "the photos folder, each part once; replies like GCS `storage#object`, 404 for an unknown upload id, a part already stored, a body that is not a JPEG "
                               + "of a game window's size at most (7680 x 4320), a data volume short of space and past the account's daily uploads. A body over 6 MiB gets 413 unread.")
              .QueryParams(("uploadType", "`resumable`"), ("upload_id", "photo id from the update 11 URL"), ("part", "`thumb` for the thumbnail"))
              .Body<byte[]>("image/jpeg").Produces(200, contentType: "application/json").Produces(404, contentType: "application/json").Produces(413, contentType: "application/json");
            var photo = Handle(game, r =>
                r.Method is "GET" or "HEAD" && r.Path.StartsWith(State.PHOTO_PREFIX, StringComparison.Ordinal)
                && s.PhotoBytes(r.Path, knownOnly: true) is { } bytes
                    ? new(200, [("Content-Type", "image/jpeg"), ("X-Content-Type-Options", "nosniff"), ("Content-Security-Policy", "sandbox")], bytes, "state")  // a restored file is whatever its zip held: never run as a page
                    : null);
            Func<HttpContext, Task<Reply>> read = async ctx =>
            {
                try
                {
                    return await photo(ctx);
                }
                catch (Exception e) when (e is not BadHttpRequestException and not PictureReadRefused)  // the client's fault keeps its 4xx; a refused read is answered, unreported, in ServerApp, which a sent response would skip
                {
                    await SendFailedReadAsync(ctx.Response);
                    throw;
                }
            };
            gs.MapGet(State.PHOTO_PREFIX + "{**name}", read)
              .WithName("Photo").WithSummary("A stored photo")
              .WithDescription("Photos uploaded through UploadPhoto, by account id and file name. Public: the link is the access, and the file name holds a token nobody can guess.")
              .PathParams(("name", "`<account id>/<photo id>-<photo_type>-<token>[-thumb].jpg`")).Produces(200, contentType: "image/jpeg");
            gs.MapMethods(State.PHOTO_PREFIX + "{**name}", ["HEAD"], read).ExcludeFromDescription();
        }

        var api = Group(app, game.Api, "Web API (api_host, /v1)");
        if (s != null)
        {
            api.MapExactPost(game, MOVE_MULTIPLE2, r => Own(game, r, (a, under) => new(200, JsonAnyOrigin(), s.MoveMultiple2Reply(a, r.Body, under), "state")))
               .WithName("MoveItems").WithSummary("Move inventory items between slots, clone ammunition stacks")
               .WithDescription("Reply `null`, or `{placeholder: new guid}` (a number) for the stacks cloned by this request: a full box of an owned ammunition per placeholder, with unlimited ammunition on. Plain HTTP in the client.")
               .Body<MoveMultiple2Form>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, BUY, r => Own(game, r, (a, under) => WriteLimited(s, a, State.Write.Store) is { } limited ? limited : new(200, JsonAnyOrigin(), s.BuyReply(a, r.Body, s.Store.LaunchOf(under)), "state")))
               .WithName("Buy").WithSummary("Buy a catalogue item")
               .WithDescription("Charges now (the store's price: the catalogue's or `store_items`', or the sale price while a `store_sales` sale of the operator applies, rounded half up, as the "
                                + "store shows it); the items (`update: 10`) and the new balance (`update: 15`) come with the "
                                + "next heartbeat. Between hunts the next connect carries the items and the first heartbeat "
                                + "still the balance. `{\"success\": false}` for an unknown item, a missing price, a service, "
                                + "too little currency or an item that got dearer in `store_items` since the game started.")
               .Body<BuyForm>(Form).Produces<BuyReply>();
            api.MapExactPost(game, ACTIVATE_ITEM, r => !s.Online ? null : Own(game, r, a => WriteLimited(s, a, State.Write.Mission) is { } limited ? limited : new(200, JsonAnyOrigin(), s.ActivateItemReply(a, r.Body), "state")))
               .WithName("ActivateItem").WithSummary("Use a service item: the Resume Streak card of the daily missions")
               .WithDescription("Form `item_id`: item 1051 uses up one Resume Streak card of a player whose daily streak is broken and continues the streak (docs/server.md, \"Daily missions\"); "
                                + "`{\"success\": true}`, else `{\"success\": false}` (another item, no card, no broken streak) with nothing used.")
               .Body<ActivateForm>(Form).Produces<BuyReply>();
            api.MapMethods(DISCOUNTS, ["GET", "POST"], Handle(game, r => r.Path == DISCOUNTS && r.Method is "GET" or "POST" ? new(200, JsonAnyOrigin(), s.DiscountsReply(), "state") : null))
               .WithName("Discounts").WithSummary("The store's em$ discounts of today")
               .WithDescription("`[{item_id, percentage, start_ts, end_ts}]`: the items on sale in em$ now under the operator's `store_sales` (docs/server.md#store-sales), which the game's store takes off today's prices; `[]` without a sale. "
                                + "A gm$ sale is not in it (the original's discounts are em$ only).")
               .Produces(200, contentType: "application/json");
            api.MapExactPost(game, REFILL_BARREL, r => !s.Online ? null : Own(game, r, (a, under) => WriteLimited(s, a, State.Write.Store) is { } limited ? limited : new(200, JsonAnyOrigin(), s.RefillBarrelReply(a, r.Body, launch: s.Store.LaunchOf(under)), "state"), WithJsonToken(r)))
               .WithName("RefillBarrel").WithSummary("Fill a placed feeder with the bait the account owns (the Bait Sites page's Refill)")
               .WithDescription("Moves bait of the feeder's kind into it up to `max_amount` (at most 50) and restarts its timers (docs/server.md, \"Bait feeders\"). Paid with a refill pack (`pack`, one use) or the refill service's em$ (`gold`) or gm$ (`silver`) price. "
                                + "`{price, success: true, metadata}` with the feeder's new fields, or `{\"success\": false}`.")
               .Body<RefillBarrelRequest>("application/json").Produces<RefillBarrelReply>();
            api.MapExactPost(game, LAUNCH_START, r => Own(game, r, (a, under) =>
                {
                    var launched = s.Online ? game.Tokens!.Launch(a, null, under) : null;
                    if (s.Online && launched is null) return Denied(game, r);  // Sign out everywhere ended the token meanwhile
                    s.NoteLaunch(a, r.Body, r, under);
                    return launched is null ? null : new(200, JsonAnyOrigin(), Py.DumpBytes(launched), "state");  // offline: the miss reply
                }))
               .WithName("LaunchStart").WithSummary("Launch a hunt in a reserve")
               .WithDescription("Opens a new expedition at `start` in `reserve` (closing any open one); with a tent's define as `loctype`, `start` is the guid of one of the account's tents placed in `reserve` and the "
                                + "connect spawns there. Reply: `{access_token, refresh_token, "
                                + "session, status}` with fresh tokens of the player; a local server has no answer. A non-zero `loadout_id` of one of the account's loadouts sets its item slots first.")
               .Body<LaunchStartForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, LAUNCH_START_MP, r => !s.Online ? null : Own(game, r, (a, under) =>
                {
                    if (s.Store.CreateTokenUnder(under, a, Lifetimes.Session) is not { } session) return Denied(game, r);
                    if (game.Tokens!.Launch(a, session, under) is not { } launched)
                    {
                        s.Store.DeleteToken(session);
                        return Denied(game, r);
                    }
                    s.HostGame(a, session, r.Body, r, under);  // only once every token is issued
                    return new(200, JsonAnyOrigin(), Py.DumpBytes(launched), "state");
                }))
               .WithName("LaunchStartMp").WithSummary("Host a multiplayer hunt")
               .WithDescription("Opens a session with the caller as its host and a hunt as at LaunchStart. The session is open for Launch/join once the host's game has reported its port (heartbeat event 29) and "
                                + "ends with the host (its disconnect, or silence). Reply as LaunchStart; the `session` is the token the game connects with, and its connect reply says it is the host. Community server only.")
               .Body<StartMpForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, LAUNCH_JOIN, r => !s.Online ? null : Own(game, r, (a, under) =>
                {
                    // no launch language is noted: the game that sends this is already running, in the language of its own launch (POST /auth/launch), and sends none
                    JsonObject? launched = null;
                    var (error, _) = s.JoinGame(a, r.Body, r, under, session =>
                    {
                        launched = game.Tokens!.Launch(a, session, under);
                        if (launched is null) s.Store.DeleteToken(session);  // the launch lost to a Sign out everywhere
                        return launched is not null;
                    });
                    if (error is null) return new(200, JsonAnyOrigin(), Py.DumpBytes(launched!), "state");
                    return error == State.SignedOut ? Denied(game, r) : new(200, JsonAnyOrigin(), Py.DumpBytes(new JsonObject { ["errorCode"] = 23, ["message"] = "USER_CANT_JOIN" }), "state");
                }))
               .WithName("LaunchJoin").WithSummary("Join a multiplayer hunt")
               .WithDescription("Adds the caller to the session `network_id` of Network/list and opens a hunt in its reserve (at the session's time unless `time` is sent). Reply as LaunchStart; the connect of the "
                                + "returned `session` names the host and how to reach it. HTTP 200 `{\"errorCode\": 23, \"message\": \"USER_CANT_JOIN\"}` for a wrong password, a full session, a friends-only session of a non-friend, "
                                + "a session whose host banned the caller (`User/ban_player`), a hunterscore outside the session's range, the host's own session, an unknown session, a session whose host is not ready (it has not reported its port yet, its game never registered with the punch-through server, or it connected over IPv6, which the game cannot use), and a `host_tent` start that is no tent of the host. Community server only.")
               .Body<JoinForm>(Form).Produces(200, contentType: "application/json");
            api.MapMethods(NETWORK_LIST, ["GET", "POST"], Handle(game, r => s.Online && r.Path == NETWORK_LIST && r.Method is "GET" or "POST" ? new(200, JsonAnyOrigin(), s.NetworkListReply(), "state") : null))
               .WithName("NetworkList").WithSummary("The open multiplayer sessions")
               .WithDescription("No token (the original refuses one). `[{id, name, handle, host, description, password, public, singleplayer, freeplayers, hs_min, hs_max, max_players, start_ts, clients_len, "
                                + "clients: [{user_id, handle, guid, color, avatar, x, y, z, hunterscore}], reserve: {id, define, name, species, border}}]`, oldest first; `id` is the `network_id` of Launch/join. Without a token the caller is unknown: `x`, `y`, `z` are 0 for the players of a friends-only or password session. `[]` on a local server.")
               .Produces(200, contentType: "application/json");
            api.MapExactPost(game, MAP_LOCATIONS, r => !s.Online ? null : Own(game, r, a => new(200, JsonAnyOrigin(), s.MapLocationsReply(r.Body), "state")))
               .WithName("MapLocations").WithSummary("The locations of a multiplayer session's reserve")
               .WithDescription("`[{id, define, name, description, reserve, type, pos, metadata}]` of the catalogue's locations in the reserve of the session `network_id` (else of `reserve`).")
               .Body<MapLocationsForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, START_SINGLE_PLAYER, r => Own(game, r, (a, under) => LaunchSession(game, r, a, under, _ => s.NoteLaunch(a, r.Body, r, under))))
               .WithName("StartSinglePlayer").WithSummary("Start a single-player session in a reserve")
               .WithDescription("Opens a new expedition at `lodge_id` in `reserve` (closing any open one). Reply `{session_id, network_id}`: the session is the "
                                + "first segment of the launch URL (and the game's `X-Hun-Session`), and it is set as cookies too. `loadout_id` as at LaunchStart.")
               .Body<StartSinglePlayerForm>("application/json").Produces(200, contentType: "application/json");
            api.MapExactPost(game, START_TUTORIAL, r => Own(game, r, (a, under) =>
                {
                    var id = long.TryParse(FormValue(r, "tutorial_id"), out var n) ? (n == 0 ? 1 : n) : 0;  // 0 is the first tutorial
                    return s.Tutorial(id) is null ? new Reply(400, JsonAnyOrigin(), Py.DumpBytes(new JsonObject { ["err"] = "unknown tutorial" }), "state") : LaunchSession(game, r, a, under, session => s.NoteTutorial(a, session, id));
                }))
               .WithName("StartTutorial").WithSummary("Start a tutorial")
               .WithDescription("Like StartSinglePlayer, for the catalogue's tutorial `tutorial_id` (0 is 1; 400 for any other). Opens no expedition: the session's connect "
                                + "carries the tutorial (`mode` 1), and nothing its game moves (Inventory/move_multiple2, heartbeat event 8) changes the account's items.")
               .Body<StartTutorialForm>("application/json").Produces(200, contentType: "application/json");
            // the previous in-game page (PreviousPage.cs) asks this before it reads the catalogue, and keeps a catalogue while the answer is the same
            api.MapExactPost(game, APPLICATION_TOKEN, r => new(200, JsonAnyOrigin(), Py.DumpBytes(new JsonObject { ["token"] = s.CatalogueVersion() }), "state"))
               .WithName("ApplicationToken").WithSummary("Whether the in-game pages' catalogue is current")
               .WithDescription("`{token}`: a value that changes with the catalogue; the previous in-game page reads the catalogue again when it differs.")
               .Produces(200, contentType: "application/json");
            api.MapExactPost(game, CLIENT_APPLICATION, r => new(200, JsonAnyOrigin(), s.ClientApplicationReply(MissionTexts.RequestLanguage(r)), "state"))
               .WithName("ClientApplication").WithSummary("The catalogue the in-game pages read")
               .WithDescription("The species, items, reserves and locations of the player state (missions only with a catalogue file).")
               .Body<LangForm>("application/json").Produces(200, contentType: "application/json");
            // the game's JWT, asked for by the game on its own host and by the pages on the API host; a local server has no answer
            Func<Req, Reply?> jwt = r =>
            {
                if (!s.Online) return null;
                if (s.Ips.Banned(r.Ip)) return Denied(game, r);  // a banned address gets a banned account's refusal, as at every token of the game (Own)
                foreach (var token in WithJsonToken(r))  // the first token that resolves wins, account and launch from the same row
                    if (s.Store.ResolveTokenWithLaunch(token) is var (account, launch))
                        return game.Tokens!.Jwt(account, launch, Store.Credential.OfToken(token)) is { } made ? new(200, JsonAnyOrigin(), Py.DumpBytes(new JsonObject { ["token"] = made }), "state") : Denied(game, r);
                return Denied(game, r);
            };
            foreach (var (group, name) in new[] { (gs, "GameJwt"), (api, "ApiJwt") })
                group.MapExactPost(game, JWT, jwt).WithName(name).WithSummary("A JWT for the game API v2")
                     .WithDescription("`{token}`: a three-part token that expires in 30 minutes and resolves to the account of `oauth_access_token`.")
                     .Body<TokenForm>("application/json").Produces(200, contentType: "application/json");
            api.MapExactPost(game, OAUTH_TOKEN, r => !s.Online ? null : !s.Ips.Banned(r.Ip) && FormValue(r, "oauth_refresh_token") is { } refresh
                    && refresh.StartsWith(Lifetimes.RefreshPrefix, StringComparison.Ordinal) && s.Store.UseRefreshToken(refresh) is { } owner
                    && game.Tokens!.Renew(refresh, owner.Account, owner.Launch) is { } renewed ? new(200, JsonAnyOrigin(), Py.DumpBytes(renewed), "state") : Denied(game, r))
               .WithName("RenewToken").WithSummary("A new access token for a refresh token")
               .WithDescription("`{access_token, refresh_token, expires, user_id, account_id}`; the refresh token is not rotated: it comes back as it came, and ends after 24 hours without a use or 7 days after its creation.")
               .Produces(200, contentType: "application/json");
            gs.MapMethods(ProtocolLiterals.LauncherBase + "/{**rest}", ["GET", "POST"], Handle(game, r => s.Online ? LauncherCall(r) : null))
              .WithName("LauncherCalls").WithSummary("The old launcher's own calls: token, initialise, compatibleHardware, ping")
              .WithDescription("Answered on a community server.");
            app.MapAuth(game);
            app.MapAccount(game);
            app.MapLinkedRoles(game);
            app.MapBugBounty(game);
            app.MapHunters(game);
            app.MapCatalog(game);
            app.MapStats(game);
            app.MapNews(game);
            app.MapContent(game);
            app.MapMaintenance(game);
            api.MapExactPost(game, CHAT_CONVERSATIONS, r => Own(game, r, a => new(200, JsonAnyOrigin(), s.ConversationsReply(a), "state")))
               .WithName("ChatConversations").WithSummary("Inbox threads")
               .WithDescription("The server's thread (non-permitted ammo notices), newest message as preview; `[]` when empty.")
               .Body<TokenForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, CHAT_CONVERSATION, r => Own(game, r, a => new(200, JsonAnyOrigin(), s.ConversationReply(a, r.Body), "state")))
               .WithName("ChatConversation").WithSummary("One thread, newest first; marks it read")
               .Body<UserForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, SKILL_LIST, r => Own(game, r, a => s.SkillListReply(a, r.Body) is { Length: > 0 } reply
                    ? new(200, JsonAnyOrigin(), reply, "state")
                    : null))
               .WithName("SkillList").WithSummary("Skill numbers of a player")
               .WithDescription("The player's own skills from the state (level plus the fraction of its span); for other players a local "
                                + "server has no answer and a community server sends the skills of a player he may see (his friends, whoever a board shows him), else empty skills.")
               .Body<UserForm>(Form).Produces<SkillNumbers>();
            api.MapExactPost(game, STATISTICS_TOTAL, r => Own(game, r, a => s.StatisticsReply(a, r.Body) is { Length: > 0 } reply
                    ? new(200, JsonAnyOrigin(), reply, "state")
                    : null))
               .WithName("StatisticsTotal").WithSummary("Statistics of a player")
               .WithDescription("The restored statistics plus the server hunts (the open one so far) (`data`, `distance`, `duration`): the player's own on a local "
                                + "server (other players and unrestored accounts: the miss reply), on a community server those of a player he may see (his friends, whoever a board shows him; anyone else, an unknown, banned or recorded user id gets empty statistics).")
               .Body<UserForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, ACHIEVEMENT_STATS, r => Own(game, r, a => s.AchievementReply(a, r.Body) is { Length: > 0 } reply
                    ? new(200, JsonAnyOrigin(), reply, "state")
                    : null))
               .WithName("AchievementStats").WithSummary("Achievements of a player with their earn times")
               .WithDescription("The restored achievements and those earned on a community server, with their earn times: the player's own on a local "
                                + "server (other players and unrestored accounts: the miss reply), on a community server those of a player he may see (`[]` for anyone else and an unknown, banned or recorded user id).")
               .Body<UserForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, LEADERBOARD_PERSONAL, r => Own(game, r, a => s.PersonalBestReply(a, r.Body) is { Length: > 0 } reply
                    ? new(200, JsonAnyOrigin(), reply, "state")
                    : null))
               .WithName("LeaderboardPersonal").WithSummary("A player's personal bests of a season")
               .WithDescription("`{status, data: [{specie, score, distance}]}` of the `user_id` and `season_no` (0 all time, 1 the restored harvests, 2 and later this server's seasons, [docs/server.md](server.md#leaderboards-and-seasons)): "
                                + "the best score and the longest range of each species among the account's harvests of that season, `{distance` in mm, `confirm_ts`, `weapon_id`, `animal_id`, `gender`, `texture`, `score`, `species}` "
                                + "(on a community server the player's own or a player he may see, `{status: done, data: []}` for anyone else, an unknown, banned or recorded user id and for a season with none); a local server has no answer for other players.")
               .Body<PersonalForm>(Form).Produces(200, contentType: "application/json");
            // the boards of the original's pages: a player's token, community server only, the current season (leaderboards_all, leaderboard_details, current_personal) or an ended one (hall of fame);
            // no board answers past its top 100 but the player's own window (docs/server.md#who-sees-whom)
            var site = $"https://{game.Web}";
            api.MapExactPost(game, LEADERBOARDS_ALL, r => !s.Online ? null : Own(game, r, a => FormValue(r, "type") is { } type && (type == "1" || type == "2")
                    ? new(200, JsonAnyOrigin(), s.BoardsAllReply(type == "2", site, a), "state") : null))
               .WithName("LeaderboardsAll").WithSummary("The species boards of the current season: the best 5 of each")
               .WithDescription("`[{id, define, name, scoretype, total, records: [{id, animal_id, rank, scoretype, score, scoreType, user: {id, handle, avatar}}]}]` for `type` 1 (score) or 2 (range, `score` in metres), one block per species with a ranked hunter. "
                                + "`id` and `animal_id` of a record are the kill's id (a restored one's original id). Needs a player's token (else the expired-token reply). Community server only.")
               .Body<BoardTypeForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, LEADERBOARD_DETAILS, r => !s.Online ? null : Own(game, r, a => FormValue(r, "type") is { } type && (type == "1" || type == "2") && long.TryParse(FormValue(r, "species"), out var species)
                    && s.BoardDetailsReply(type == "2", species, site, a) is { } details ? new(200, JsonAnyOrigin(), details, "state") : null))
               .WithName("LeaderboardDetails").WithSummary("One species' board of the current season: the best 100 and the player's window")
               .WithDescription("`{id, define, name, scoretype, total, position, records: [...]}` as LeaderboardsAll: the best 100 records, then those of the token's player's place and the 50 above and below it that are past the top 100; `position` null. "
                                + "Needs a player's token (else the expired-token reply). Community server only; a species the catalogue lacks is not answered.")
               .Body<BoardDetailsForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, HALL_OF_FAME, r => !s.Online ? null
                    : Own(game, r, a => new(200, JsonAnyOrigin(), s.HallOfFameReply(long.TryParse(FormValue(r, "season_no"), out var n) ? n : null, site, a), "state")))
               .WithName("LeaderboardsHallOfFame").WithSummary("The Hall of Fame of an ended season")
               .WithDescription("`[{speciesId, score, range}]`, the best score (`score` a text) and the best range of each species of the season `season_no` (default the one before the current season); `[]` for the current season, 0 and a season that does not exist. A species with no winner is left out. "
                                + "Needs a player's token (else the expired-token reply). Community server only.")
               .Body<SeasonNoForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, CURRENT_PERSONAL, r => !s.Online ? null
                    : Own(game, r, a => new(200, JsonAnyOrigin(), s.CurrentPersonalReply(a, long.TryParse(FormValue(r, "user_id"), out var id) ? id : -1), "state")))
               .WithName("LeaderboardCurrentPersonal").WithSummary("A player's places on the boards of the current season")
               .WithDescription("`[{species_id, score: {total, rank, animal_id, score}, distance_min: {...}}]` of the `user_id`, one row per species it is ranked in (`total` and `rank` its place, `score` the score or the range in metres); `[]` for an unknown, banned or recorded user id "
                                + "and for a player the token's player cannot see (docs/server.md#who-sees-whom). Needs a player's token (else the expired-token reply). Community server only.")
               .Body<UserForm>(Form).Produces(200, contentType: "application/json");
            // the season the original's pages read: the current one
            api.MapExactPost(game, APPLICATION, r => s.CatalogueFile is not { } catalogue ? null
                    : s.Online ? new(200, Json(), State.WithGmPrices(s.WithSeason(s.Localized(s.VisibleCatalogue(catalogue), MissionTexts.RequestLanguage(r)))), "patch") : DataReply(s.ItemTexts.Corrects ? s.Localized(s.StockedCatalogue(catalogue), null) : s.StockedCatalogue(catalogue)))
               .WithName("Application").WithSummary("The application catalogue, with the current leaderboard season and the missions, items, bundles, species, reserves and places in the game's language")
               .WithDescription("The `catalogue.json` file with `season` the current leaderboard season ([docs/server.md](server.md#leaderboards-and-seasons)) and, for the request's `lang` (`de_DE`), the titles, descriptions and objectives of the missions and mission groups ([docs/server.md](server.md#mission-texts)) and the names, variants and descriptions of the items and bundles and the names of the species, reserves and places ([docs/server.md](server.md#item-texts)) in that language; missions of events that are not running, and the packs then left empty, are left out (docs/server.md#hidden-event-missions); items without a gm$ price carry 17 × their em$ price as `silver_price` (docs/server.md#the-store-catalogue); the items and bundles of the `store_items` setting carry its prices and sale flags, a bundle it takes out of the store is left out (docs/server.md#store-items); a local server sends the file unchanged but for `store_items`.")
               .Produces(200, contentType: "application/json");
            api.MapExactPost(game, AVATARS, r => !s.Online ? DataReply(s.AvatarsFile) : s.AvatarListReply(s.Authenticate(r.Tokens(), r.Ip)) is not { } list ? null : new(200, JsonAnyOrigin(), list, "state"))
               .WithName("Avatars").WithSummary("The game's avatars, the store's included")
               .WithDescription("`[{id, define, name, url, gender, unlocked, unlock_item_id}]`: the `avatars.json` list, then the avatars the store sells ([docs/server.md](server.md#avatars)); `unlocked` is true for a free avatar (`unlock_item_id` null) "
                                + "and for a store avatar whose item the request's account owns (without a token: false). A local server sends the file unchanged.")
               .Produces(200, contentType: "application/json");
            api.MapExactPost(game, CHALLENGES, r => DataReply(s.ChallengesFile))
               .WithName("Challenges").WithSummary("The challenge definitions")
               .WithDescription("The operator's `challenges.json` unchanged ([docs/server.md](server.md#data-files)); without the file the miss reply `null`.")
               .Produces(200, contentType: "application/json");
        }
        api.MapGet(FEED_DATA, Handle(game, r => r.Method == "GET" && r.Path == FEED_DATA ? FeedData() : null))
           .WithName("FeedData").WithSummary("Launcher news: `{posts, splashes}`")
           .WithDescription("No `posts`; `splashes` holds the server notice.").Produces(200, contentType: "application/json");
        if (s != null)
        {
            // Base: the endpoint's empty shape on a community server (EmptyReplies), none on a local one.
            // `user_id` of another player the token's account may see is that player's hunts, see State.HuntsOf; anyone else's is the base.
            api.MapExactPost(game, PUBLIC_EXPEDITION, r => game.Base(r) is { } hit
                    ? Own(game, r, a => s.HuntsOf(a, r.Body) is { } who ? new(hit.Status, hit.Headers, s.ExpeditionReply(who, hit.Body, r.Body), "state") : null)
                    : null)
               .WithName("LastHunt").WithSummary("One expedition (the latest, or `expedition_id`) with its kills and stats")
               .WithDescription("`stats` of a hunt that is open are those of its events so far (`duration` the time since it started, `distance` 0 until the hunt ends); `expedition_id` picks an older hunt (an unknown id and the "
                                + "time before the first server hunt: a hunt a restore saved, else `null`). "
                                + "`user_id` of another player is that player's hunt when the player may see him (his friends, whoever a board shows him); anyone else, an unknown or banned one is the base reply, so walking user ids finds nothing.")
               .Body<ExpeditionForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, EXPEDITION_LIST, r => game.Base(r) is { } hit
                    ? Own(game, r, a => s.HuntsOf(a, r.Body) is { } who ? new(hit.Status, hit.Headers, s.ExpeditionListReply(who, hit.Body, r.Body), "state") : null)
                    : null)
               .WithName("Expeditions").WithSummary("Expedition history, newest first")
               .WithDescription("Server expeditions ahead of the hunts a restore saved, paged by `offset` and `limit` "
                                + "(a community server: empty). `user_id` of another player the player may see is that player's list; anyone else, an unknown or banned one is the base reply.")
               .Body<ExpeditionListForm>(Form).Produces(200, contentType: "application/json");
            foreach (var (path, name) in new[] { (ME, "Me"), (POLL, "Poll") })
            {
                Func<Req, Reply?> profile = r => game.Base(r) is not { } hit ? null : Own(game, r, a =>
                    {
                        var reply = (JsonObject)JsonNode.Parse(hit.Body)!;
                        if (path == ME)
                            reply = s.MeReply(a, reply) ?? reply;
                        else
                        {
                            if (s.Online)
                                reply["avatar"] = s.Avatar(a);
                            // the current build's keys, whatever the base reply had
                            reply["campaign_stylesheet"] ??= false;
                            reply["community_campaign_stylesheet"] ??= false;
                            reply["active_campaign"] ??= false;
                            reply["last_hunt_update_ts"] = s.LastHuntUpdate(a);
                        }
                        var wallet = s.Wallet(a);
                        reply["gms"] = wallet["gm"]!.DeepClone();
                        reply["ems"] = wallet["em"]!.DeepClone();
                        reply["unread_messages"] = s.Unread(a);
                        if (s.Online)
                            reply["friend_requests"] = s.FriendRequests(a);
                        return new(hit.Status, hit.Headers, Py.DumpBytes(reply), "state");
                    });
                api.MapExactPost(game, path, profile)
                   .WithName(name).WithSummary(name == "Me" ? "Own profile" : "Launcher poll")
                   .WithDescription("The empty profile (Me: the account's restored profile instead, when it has one) with `gms`, `ems` and "
                                    + "`unread_messages` from the state; Poll also `last_hunt_update_ts` and the campaign keys. A community server builds them from the account alone "
                                    + "(`friend_requests`: the players who asked it to be friends), "
                                    + "except Me's `rank`: the account's place by hunterscore among the accounts not banned, the recorded player's account left out.")
                   .Body<TokenForm>(Form).Produces(200, contentType: "application/json");
                if (path == ME)  // the in-game page reads it with GET and its JWT
                    api.MapGet(path, Handle(game, r => r.Method == "GET" && r.Path == path ? profile(r) : null)).WithName("MeGet")
                       .WithSummary("Own profile, read with the game API v2 JWT").Produces(200, contentType: "application/json");
            }
            // community server only: the account's items and restored trophies, from the database; another player's item list is the empty reply, its trophy list the public one
            api.MapExactPost(game, INVENTORY_LIST, r => !s.Online ? null : Own(game, r, a => s.IsOwn(a, r.Body) ? new(200, JsonAnyOrigin(), s.InventoryListReply(a), "state") : null))
               .WithName("InventoryList").WithSummary("Owned items with their definitions")
               .WithDescription("`[{item, own: [{id, slot, units, metadata, location}]}]` of the account's items; a placed item's `location` is `{reserve, pos, dir}` (`pos` in metres, `dir` the direction divided by 1000). Another player's `user_id`: `[]`.")
               .Body<UserForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, INVENTORY_DICT, r => !s.Online ? null : Own(game, r, a => s.IsOwn(a, r.Body) ? new(200, JsonAnyOrigin(), s.InventoryDictReply(a), "state") : null))
               .WithName("InventoryDict").WithSummary("Owned items by item id")
               .WithDescription("`{<item id>: [{id, slot, units, metadata, location}]}` of the account's items, the rows of Inventory/list. Another player's `user_id`: `{}`.")
               .Body<UserForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, TROPHY_LIST, r => !s.Online ? null : Own(game, r, a => s.TrophyListReply(a, r.Body, MissionTexts.RequestLanguage(r)) is { } reply ? new(200, JsonAnyOrigin(), reply, "state") : null))
               .WithName("TrophyList").WithSummary("A player's restored trophies, one page")
               .WithDescription("`{total, trophies}` of the `user_id`: the player's own, or without its hidden trophies those of a player he may see (his friends, whoever a board shows him); the empty reply for anyone else and an unknown or banned one.")
               .Body<UserForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, GALLERY_LIST, r => !s.Online ? null : Own(game, r, a => s.GalleryListReply(a, r.Body) is { } reply ? new(200, JsonAnyOrigin(), reply, "state") : null))
               .WithName("GalleryList").WithSummary("A player's gallery photos, one page")
               .WithDescription("`{total, photos: [{id, type, url, thumbnail, label, animal}]}` of the `user_id` (the player's own without one) from the photos the game uploaded, newest first by their time (`photos.ts`), `offset` and `limit` page it; "
                                + "a player he may see is listed too (his friends, whoever a board shows him); the empty reply for anyone else and an unknown or banned one.")
               .Body<UserForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, GALLERY_DELETE, r => !s.Online ? null : Own(game, r, a => new(200, JsonAnyOrigin(),
                    long.TryParse(FormValue(r, "photo_id"), out var id) && TryDeletePhoto(s, a, id) ? "true"u8.ToArray() : "false"u8.ToArray(), "state")))
               .WithName("GalleryDelete").WithSummary("Delete a photo of the player's own gallery")
               .WithDescription("Form `oauth_access_token`, `photo_id`: `true`, or `false` for an id that is not one of the player's own photos.")
               .Body<TokenForm>(Form).Produces(200, contentType: "application/json");
            // the wallet history (community server only): the restored pages and this server's changes, newest first; another player's `user_id` is the empty reply
            foreach (var (path, name, currency) in new[] { (WALLET_TRANSACTIONS, "WalletTransactions", "em"), (WALLET_SILVER_TRANSACTIONS, "WalletSilverTransactions", "gm") })
                api.MapExactPost(game, path, r => !s.Online ? null : Own(game, r, a => s.WalletListReply(a, currency, r.Body) is { } reply ? new(200, JsonAnyOrigin(), reply, "state") : null))
                   .WithName(name).WithSummary($"The player's {(currency == "em" ? "em$" : "gm$")} history, one page")
                   .WithDescription($"`[{{id, created, type: {{id: C|D, name}}, amount, preBalance, postBalance, summary, mission, items, qty}}]`: {State.WalletPageSize} rows from `offset`, newest first, "
                                    + "the rows a restored backup brought and this server's purchases and rewards; the empty reply for another player's `user_id`.")
                   .Body<TokenForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, WALLET_SPENT, r => !s.Online ? null : Own(game, r, a => s.WalletSpentReply(a, r.Body) is { } reply ? new(200, JsonAnyOrigin(), reply, "state") : null))
               .WithName("WalletSpent").WithSummary("The player's totals spent")
               .WithDescription("`{spent, silver_spent}`: em$ and gm$ paid, restored plus this server's purchases; the empty totals for another player's `user_id`.")
               .Body<TokenForm>(Form).Produces(200, contentType: "application/json");
            // missions (community server only; without a catalogue of missions the empty replies of EmptyReplies): the player's own, from the missions tables
            api.MapExactPost(game, MISSIONS, r => !s.Online ? null : Own(game, r, a => s.MissionsReply(a) is { } reply ? new(200, JsonAnyOrigin(), reply, "state") : null))
               .WithName("Missions").WithSummary("The player's missions")
               .WithDescription("`{active, completed, available, states, auto_mission_activate, activate_only_favourite, hide_completed_favourite, favourites, only_this_reserve, hunt_reserve}` from the catalogue's missions and "
                                + "the account's states (`states` has an entry for every id listed: 1 available, 2 active with the ids of its finished `objectives`, 3 completed). `available` is derived: "
                                + "every dependency completed, not active, not completed. A restored backup's mission page is copied into the account the first time it is read.")
               .Body<TokenForm>(Form).Produces(200, contentType: "application/json");
            foreach (var (path, name, summary, description) in new[]
            {
                (MISSION_ACTIVATE, "MissionActivate", "Activate an available mission", "Form `mission_id`: `true`, `false` for a mission that is unknown or not available."),
                (MISSION_ACTIVATE_ALL, "MissionActivateAll", "Activate every available mission", "`true`."),
                (MISSION_AUTO, "MissionAuto", "Switch the automatic activation of unlocked missions", "Form `auto_mission_activate` (`true`/`false`): `true`."),
                (MISSION_ONLY_FAVOURITE, "MissionOnlyFavourite", "Limit the automatic activation to favourite mission packs", "Form `activate_only_favourite` (`true`/`false`): `true`."),
                (MISSION_HIDE_COMPLETED, "MissionHideCompleted", "Hide the completed missions of favourite mission packs", "Form `hide_completed_favourite` (`true`/`false`): `true`."),
                (MISSION_FAVOURITE, "MissionFavourite", "Add or remove a favourite mission pack", "Form `group_id`, `is_favourite` (`true`/`false`): `true`, `false` for a group id that is not a number."),
                (MISSION_ONLY_RESERVE, "MissionOnlyReserve", "Switch the missions page's box \"Only this reserve\"", "Form `only_this_reserve` (`true`/`false`): `true`, `false` for any other value."),
            })
                api.MapExactPost(game, path, r => !s.Online ? null : Own(game, r, a => WriteLimited(s, a, State.Write.Mission) is { } limited ? limited : s.MissionCall(a, path[(path.LastIndexOf('/') + 1)..], r.Body) is { } ok
                        ? new(200, JsonAnyOrigin(), ok ? "true"u8.ToArray() : "false"u8.ToArray(), "state") : null))
                   .WithName(name).WithSummary(summary).WithDescription(description)
                   .Body<TokenForm>(Form).Produces(200, contentType: "application/json");
            // daily missions (community server only; without them the empty replies of EmptyReplies): the player's own streak
            api.MapExactPost(game, DAILY_CALENDAR, r => !s.Online ? null : Own(game, r, a => s.DailyCalendarReply(a, MissionTexts.RequestLanguage(r)) is { } reply ? new(200, JsonAnyOrigin(), reply, "state") : null))
               .WithName("DailyMissionCalendar").WithSummary("The player's daily mission calendar and streak")
               .WithDescription("`{is_frozen, mission_end, broken_streak_info: {has_broken_streak, streak_larger}, calendar}`: 7 days of the streak with their difficulty and reward, "
                                + "today's holding the mission of the date (the same for every player) and the objectives finished; `is_frozen` is always 0 (a new streak starts by itself after a broken one).")
               .Body<TokenForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, DAILY_ACTIVATE, r => !s.Online ? null : Own(game, r, a => WriteLimited(s, a, State.Write.Mission) is { } limited ? limited : s.DailyActivate(a) is { } ok
                    ? new(200, JsonAnyOrigin(), Py.DumpBytes(new JsonObject { ["success"] = ok }), "state") : null))
               .WithName("DailyMissionActivate").WithSummary("Start the daily mission streak")
               .WithDescription("`{\"success\": true}`: the streak is active by itself and is kept.")
               .Body<TokenForm>(Form).Produces(200, contentType: "application/json");
            // challenges (community server only): the completed ones of a player the token's account may see (State.SeenAccount), from the challenges table
            Reply? userChallenges(Req r) => !s.Online ? null : new(200, JsonAnyOrigin(), s.Authenticate(r.Tokens(), r.Ip) is { } a && long.TryParse(FormValue(r, "user_id"), out var id) && s.SeenAccount(a, id) is { } who
                ? s.ChallengesReply(who.ToString(CultureInfo.InvariantCulture)) : "{}"u8.ToArray(), "state");
            api.MapExactPost(game, USER_CHALLENGES, userChallenges)
               .WithName("UserChallenges").WithSummary("A player's completed challenges")
               .WithDescription("`{<challenge id>: {id, user_id, challenge_id, objectives, objectives_hash, completed, challenge_date}}` of the `user_id` (form), one entry for each challenge it completed "
                                + "(the restored ones and those this server tracked from the hunt's events); a challenge never completed has no entry. Needs a player's token: the player's own, or a player he may see (himself, his friends, whoever a board shows him); `{}` for anyone else and without a token.")
               .Body<UserForm>(Form).Produces(200, contentType: "application/json");
            api.MapGet(USER_CHALLENGES, Handle(game, r => r.Method == "GET" && r.Path == USER_CHALLENGES ? userChallenges(r) : null)).WithName("UserChallengesGet")
               .WithSummary("A player's completed challenges, read with GET and the `user_id` in the query").Produces(200, contentType: "application/json");
            // friends (community server only): the Friends table of the Store; a friend counts while both accounts exist here
            api.MapExactPost(game, ME_FRIENDS, r => !s.Online ? null : Own(game, r, a => new(200, JsonAnyOrigin(), s.MeFriendsReply(a), "state"), WithJsonToken(r)))
               .WithName("MeFriends").WithSummary("The account's friends, incoming requests and the user ids it asked")
               .WithDescription("`{friends: [{id, handle, avatar, fullbody_avatar, hostname, hunterscore, online}], friendCount, requests: [same], requestCount, pending: [user id]}`, sorted by handle.")
               .Body<TokenForm>(Form).Produces(200, contentType: "application/json");
            foreach (var (path, name, add) in new[] { (FRIEND_ADD, "FriendAdd", true), (FRIEND_REMOVE, "FriendRemove", false) })
                api.MapExactPost(game, path, r => !s.Online ? null : Own(game, r, a => new(200, JsonAnyOrigin(), s.FriendReply(a, r.Body, add), "state")))
                   .WithName(name).WithSummary(add ? "Ask a player to be friends, or accept their request" : "Decline or cancel a request, or remove a friend")
                   .WithDescription("`true`; `{\"errorCode\": 400}` for the player's own id, one that has no account here, and any id other than a player of his friends, requests (either way), multiplayer session or one he may see (State.SeenAccount).")
                   .Body<FriendForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, FRIENDS_LIST, r => !s.Online ? null : Own(game, r, a => new(200, JsonAnyOrigin(), s.FriendsListReply(a, r.Body), "state")))
               .WithName("FriendsList").WithSummary("The player's own friends, one page")
               .WithDescription("`{total, friends: [as Me/friends]}` of the token's own `user_id` (a player sees only his own friends); `limit` 1 to 50 (missing, empty or below 1: all). Another player's `user_id`: `{total: 0, friends: []}`; "
                                + "no `user_id`: `{\"errorCode\": 400}`; an empty or non-positive one: `null`; a non-numeric value: the handler error. Without a token: token expired.")
               .Body<FriendsListForm>(Form).Produces(200, contentType: "application/json");
            api.MapExactPost(game, BAN_PLAYER, r => !s.Online ? null : Own(game, r, a => new(200, JsonAnyOrigin(), s.BanPlayerReply(a, r.Body), "state")))
               .WithName("BanPlayer").WithSummary("The host bans a player from its games (the in-game Ban button)")
               .WithDescription("`true`, and the player is refused every join of the caller's games (`Games.Why` `banned`; the website's Settings lists the bans and lifts them); `{\"errorCode\": 400}` for the caller's own id and any id that is not a player of his multiplayer session or one he may see. "
                                + "Posted by the game's page over http to `api.<domain>`, which ignores the reply, and followed by the game's own kick.")
               .Body<BanForm>(Form).Produces(200, contentType: "application/json");
            // the profile reads (community server only): a player's token; by handle any player here (State.PublicAccount), by user id one the player may see (State.SeenAccount)
            api.MapExactPost(game, PUBLIC_USER, r => !s.Online ? null : Own(game, r, a => new(200, JsonAnyOrigin(),
                    s.PublicAccount(FormValue(r, "hostname") ?? "") is var other && (other == a || s.ReadAllowed(a)) && other is { } o ? Py.DumpBytes(s.PublicUser(o, a)) : "null"u8.ToArray(), "state")))
               .WithName("PublicUser").WithSummary("A player's public profile, by handle")
               .WithDescription("`{id, handle, hostname, avatar, hunterscore, rank, membership, membershipType, membershipTitle, online, stats: {distance, duration}}` "
                                + "of any account here, with a player's token (without: token expired); `online` only for the player himself and his friends (else false); `null` for a handle that is unknown or banned, and past the read limit.")
               .Body<HostnameForm>(Form).Produces(200, contentType: "application/json");
            var userProfile = Handle(game, r =>
            {
                var m = UserProfile.Match(r.Path);
                if (!s.Online || r.Method != "GET" || !m.Success) return null;
                return long.TryParse(m.Groups[1].Value, out var id) && s.Authenticate(r.Tokens(), r.Ip) is { } caller && s.SeenAccount(caller, id) is { } a
                    ? new(200, [("Content-Type", "application/vnd.game_data.user.profile+json"), .. Cors(r.Header)], s.UserProfileReply(a, a == caller), "state")
                    : new(404, [("Content-Type", "application/vnd.goa.error"), .. Cors(r.Header)], Encoding.UTF8.GetBytes(EmptyReplies.Missing), "state");
            });
            api.MapGet("/v1/game/user/{id}/profile", userProfile).ExcludeFromDescription();  // the current build's path of the same page
            var userRanks = Handle(game, r =>
            {
                var m = UserRanks.Match(r.Path);
                if (!s.Online || r.Method != "GET" || !m.Success) return null;
                return long.TryParse(m.Groups[1].Value, out var id) && s.Authenticate(r.Tokens(), r.Ip) is { } caller && s.SeenAccount(caller, id) is { } a
                    ? new(200, [("Content-Type", "application/vnd.game_data.user.rank+json; type=collection"), .. Cors(r.Header)], s.RanksReply(a, a == caller), "state")
                    : new(404, [("Content-Type", "application/vnd.goa.error"), .. Cors(r.Header)], Encoding.UTF8.GetBytes(EmptyReplies.Missing), "state");
            });
            api.MapGet("/v1/game/user/{id}/ranks", userRanks).ExcludeFromDescription();  // the current build's path of the same page

            var apiv2 = Group(app, game.Apiv2, "Game API v2 (apiv2_host)");
            var harvest = Handle(game, r =>
            {
                var m = Harvest.Match(r.Path) is { Success: true } old ? old : HarvestCurrent.Match(r.Path);
                if (!m.Success || !long.TryParse(m.Groups[1].Value, out var id))
                    return null;
                var taxidermize = m.Groups[2].Success;
                var account = s.Authenticate(r.Tokens(), r.Ip);  // a CORS preflight carries no token: with none it is the fallback's
                if (r.Method == "OPTIONS")
                    return account is { } owner && Has(s.HarvestReply(owner, id)) ? new(204, Cors(r.Header), [], "state") : null;
                if (account is not { } a)
                    return r.Method is "GET" or "POST" ? Denied(game, r) : null;
                if (r.Method == "GET" && !taxidermize && s.HarvestReply(a, id) is { Length: > 0 } page)
                    return new(200, [("Content-Type", "application/vnd.game.user.trophy_lodge.harvest+json"), .. Cors(r.Header)], page, "state");
                if (r.Method == "POST" && taxidermize)
                    return WriteLimited(s, a, State.Write.Store) is { } limited ? limited : TaxidermyReply(r, TaxidermyRequest(r.Body) is { } t ? s.Taxidermize(a, id, t.Product, t.Currency) : (400, "invalid"));
                return null;
            });
            apiv2.MapGet("/game/user/harvest/{id}", harvest)
                 .WithName("Harvest").WithSummary("A harvested trophy (launcher trophy page)")
                 .WithDescription("Stored with the kill's event 3; CORS for the web host.")
                 .PathParams(("id", "harvest id (= kill id)"))
                 .Produces(200, contentType: "application/vnd.game.user.trophy_lodge.harvest+json");
            apiv2.MapPost("/game/user/harvest/{id}/taxidermize", harvest)
                 .WithName("Taxidermize").WithSummary("Taxidermize a harvested trophy")
                 .WithDescription("The game's purchase of a taxidermy or, with `is_skull`, a skull mount for a harvest made here (body `{currency: gold|silver, is_skull?}`, JSON or form): takes the price of the facts file in em$ (gold) or gm$ (silver), "
                                  + "writes the store item's wallet row and sends the new balance with the next heartbeat. 200 with no body; 404 for a harvest that is unknown, restored or another player's, 409 `already`, 403 `disqualified` (the ammunition rule judges the kill unethical), "
                                  + "410 `too_late` (72 hours after the harvest, or after the day the taxidermy went live for an older one), 400 `no_skull` or `invalid`, 402 `not_enough`, each with `{error}`. Also `POST /v1/harvest/<id>/taxidermize` (the current build).")
                 .PathParams(("id", "harvest id (= kill id)"))
                 .Produces(200, contentType: "text/plain");
            api.MapPost("/v1/harvest/{id}/taxidermize", harvest).ExcludeFromDescription();  // the current build's path of the same purchase
            // the in-game confirm-kill page asks whether the harvest on its screen is the player's own to taxidermize (#1042; the served client.js, Replay.TimerFix)
            api.MapGet("/v1/harvest/screen", Handle(game, r =>
                r.Method != "GET" ? null : Own(game, r, a => new(200, JsonAnyOrigin(), Py.DumpBytes(s.HarvestScreen(a)), "state"))))
               .WithName("HarvestScreen").WithSummary("Whether the harvest on the confirm-kill screen is the player's to taxidermize")
               .WithDescription("`{taxidermy}`: false when the player's latest harvest counts for the session member who shot the animal or is already taxidermized, else true (also after a restart: the answer is kept in memory). "
                                + "`credited_to` (his handle) is added in the first case, and `bonus` `{multiplier, name}` (`name` in the launch language when the period has one in `names`, else its `name`; null when it has none) while a harvest gm$ bonus runs. "
                                + "The served in-game page asks it to enable its Taxidermize button and to show those two lines. Needs the player's token (`Authorization: Bearer`); without one, or with an unknown or expired one, the expired-token reply "
                                + "(HTTP 200 `{\"errorCode\": 5}`), which the page takes as yes.")
               .Produces(200, contentType: "application/json");
            // whether the player's game loads a lodge of another player's (#1311): the door page shows a joining player the tabs only when his launcher said so at the join (the served client.js, Replay.TimerFix)
            api.MapGet("/v1/game/user/lodge_join", Handle(game, r =>
                r.Method != "GET" ? null : Own(game, r, a => new(200, JsonAnyOrigin(), Py.DumpBytes(new JsonObject { ["lodge_join"] = s.LodgeJoinOf(a) }), "state"))))
               .WithName("LodgeJoin").WithSummary("Whether the player's game loads a lodge of another player")
               .WithDescription("`{lodge_join}`: true for a player who joined a multiplayer game whose launcher reported (`POST /auth/lodge_join`) that the game it started has every lodge patch applied, while he is in it; false for everyone else (the host included). "
                                + "Needs the player's token (`Authorization: Bearer`); without one, or with an unknown or expired one, the expired-token reply (HTTP 200 `{\"errorCode\": 5}`).")
               .Produces(200, contentType: "application/json");
            // CORS preflights and any other method: the same handler (OPTIONS answers for a stored harvest)
            foreach (var pattern in new[] { "/game/user/harvest/{id}", "/game/user/harvest/{id}/taxidermize" })
                apiv2.Map(pattern, harvest).WithOrder(1).ExcludeFromDescription();
            // the account's trophies and the lodges of a friend of the caller or a player of his game (community server only); a lodge of another player is sent unless it is locked
            var restored = Handle(game, r =>
            {
                var (lodges, own, trophies) = (Lodges.Match(r.Path), OwnLodges.IsMatch(r.Path), TrophyList.IsMatch(r.Path));
                if (!s.Online || r.Method != "GET" || !(trophies || lodges.Success || own))
                    return null;
                if (s.AuthenticateUnder(r.Tokens(), r.Ip) is not var (a, under))
                    return Denied(game, r);
                var content = s.HasSpeciesContent(a, s.Store.LaunchOf(under));  // the viewer's game has the event's content: his lodge replies and trophy list may name its coats and species
                var version = s.ContentVersionOf(a, s.Store.LaunchOf(under));  // and the content version it mounted: a lodge reply leaves out a mount it cannot build
                long? owner = own ? a : !lodges.Success ? null : s.IsUser(a, lodges.Groups[1].Value) ? a
                    : long.TryParse(lodges.Groups[1].Value, out var userId) ? s.LodgeOwner(a, userId) : null;  // the player's own lodges, else those of a friend or a player he is in a game with
                var hidden = false;  // another player's locked lodge
                var (body, type) = trophies ? (s.TrophiesReply(a, content, version), "application/json")  // ponytail: the trophy list's own media type is not known
                    : owner is not { } o ? (null, "")
                    : own || !lodges.Groups[2].Success ? (s.LodgesReply(o, o != a, content, version), "application/vnd.game.user.trophy_lodge.lodge+json; type=collection")
                    : (long.TryParse(lodges.Groups[2].Value, out var lodge) ? s.LodgeReply(o, lodge, o != a, out hidden, content, version) : null, "application/vnd.game.user.trophy_lodge.lodge+json");
                if (hidden)  // not found, on both routes (the fallback's reply to a null is a 200 `null` under /v1)
                    return new(404, [("Content-Type", "application/vnd.goa.error"), .. Cors(r.Header)], Encoding.UTF8.GetBytes(EmptyReplies.Missing), "state");
                return Has(body) ? new(200, [("Content-Type", type), .. Cors(r.Header)], body!, "state") : null;
            });
            // the lodge pages' catalogue (the same for everyone, so no token and no player state needed): from the facts file
            var lodgeCatalogue = Handle(game, r =>
                r.Method == "GET" && LodgeCatalogue.Match(r.Path) is { Success: true } m && s.LodgeCatalogueReply(m.Groups[1].Value.ToLowerInvariant()) is { } page
                    ? new(200, [("Content-Type", "application/json"), .. Cors(r.Header)], page, "state") : null);
            apiv2.MapGet("/gameengine/trophylodge/{**kind}", lodgeCatalogue).WithName("LodgeCatalogue").WithSummary("What the lodge pages draw: icons, slot types and the lodge layouts")
                 .WithDescription("`animal`, `skull`, `weapon`, `slot/animal`, `slot/weapon` and `lodge/<layout number>` (1, 3, 5 and 6; the layout's picture, styles, animal and weapon slots) "
                                  + "from the facts file; the miss reply for any other. No token. Also at `/v1/gameengine/trophylodge/...` (the current build).")
                 .PathParams(("kind", "the catalogue page")).Produces(200, contentType: "application/json");
            api.MapGet("/v1/gameengine/trophylodge/{**kind}", lodgeCatalogue).ExcludeFromDescription();
            apiv2.MapGet("/game/user/lodges", restored).WithName("OwnLodges").WithSummary("The token's own lodges")
                 .WithDescription("As Lodges for the account of the token, with no user id in the path; `[]` for an account with none. Needs the player's token (the expired-token reply without). "
                                  + "Also at `/v1/game/user/lodges` (the current build, whose lodge selection page asks here).")
                 .Produces(200, contentType: "application/vnd.game.user.trophy_lodge.lodge+json; type=collection");
            api.MapGet("/v1/game/user/lodges", restored).ExcludeFromDescription();
            apiv2.MapGet("/game/user/trophies", restored).WithName("Trophies").WithSummary("The account's trophies: restored, mounted in a restored lodge, then harvested here")
                 .Produces(200, contentType: "application/json");
            api.MapGet("/v1/game/user/trophies", restored).ExcludeFromDescription();
            apiv2.MapGet("/game/user/{id}/lodges", restored).WithName("Lodges").WithSummary("The lodges of a player, with their slots' trophies")
                 .WithDescription("The lodge rows of a restore, as edited since; each animal slot with a `trophy_id` also has its `trophy_details` (the trophy's row of "
                                  + "`/game/user/trophies`). An animal slot without trophy details is left out: its trophy is not one the account has, or the game cannot read its `trophy_id` (not an integer up to 4294967295) and it brought no details of its own. Needs a player's token: his own, one of his friends "
                                  + "or a player he is in a multiplayer game with while both are in it; the lodges of another player are sent without his locked ones. Anyone else, an unknown or banned user id gets the empty reply. Also at `/v1/game/user/<id>/lodges` (the current build).")
                 .PathParams(("id", "user id")).Produces(200, contentType: "application/vnd.game.user.trophy_lodge.lodge+json; type=collection");
            apiv2.MapGet("/game/user/{id}/lodges/{lodge}", restored).WithName("Lodge").WithSummary("One lodge of a player")
                 .WithDescription("As Lodges, but without the rack slots (`weapon_slots`) of weapons the owner has no item of; 404 for a lodge the account has not, and for a locked lodge of another player. Also at `/v1/game/user/<id>/lodges/<lodge>` (the current build).")
                 .PathParams(("id", "user id"), ("lodge", "lodge id")).Produces(200, contentType: "application/vnd.game.user.trophy_lodge.lodge+json");
            api.MapGet("/v1/game/user/{id}/lodges", restored).ExcludeFromDescription();  // the current build's paths of the same pages
            api.MapGet("/v1/game/user/{id}/lodges/{lodge}", restored).ExcludeFromDescription();
            // the account's own edits (community server only): the game sends JSON as text/plain and does not read the answer
            var edit = Handle(game, r =>
            {
                var (lodge, trophy) = (LodgeEdit.Match(r.Path), TrophyEdit.Match(r.Path));
                var leave = r.Method == "POST" && lodge.Success && !lodge.Groups[2].Success;  // the game's save on leaving a lodge or opening the editor: JSON `{name, style_id, animal_slots?, weapon_slots?}`
                if (!s.Online || !(r.Method == "PUT" || leave) || !(lodge.Success || trophy.Success))
                    return null;
                if (s.AuthenticateUnder(r.Tokens(), r.Ip) is not var (a, under))
                    return Denied(game, r);
                var version = s.ContentVersionOf(a, s.Store.LaunchOf(under));  // a save keeps the mounts this game was not sent
                var status = !long.TryParse((lodge.Success ? lodge : trophy).Groups[1].Value, out var id) ? 404
                    : trophy.Success ? s.HideTrophy(a, id, r.Body)
                    : leave ? s.SaveLodgeOfGame(a, id, r.Body, version)
                    : lodge.Groups[2].Success ? s.SaveLodgeSettings(a, id, r.Body) : s.SaveLodge(a, id, r.Body, version);
                return status == 200 ? new(200, [("Content-Type", "text/plain"), .. Cors(r.Header)], [], "state") : Rejected(game, r, status);
            });
            foreach (var (router, prefix) in new[] { (apiv2, ""), (api, "/v1") })
            {
                var current = prefix.Length > 0;  // the current build's paths are not documented twice
                if (current) router.MapPost(prefix + "/game/user/lodges/{id}", edit).ExcludeFromDescription();
                var save = router.MapPut(prefix + "/game/user/lodges/{id}", edit);
                var settings = router.MapPut(prefix + "/game/user/lodges/{id}/settings", edit);
                var hide = router.MapPut(prefix + "/game/user/trophies/{id}", edit);
                if (current)
                {
                    save.ExcludeFromDescription();
                    settings.ExcludeFromDescription();
                    hide.ExcludeFromDescription();
                    continue;
                }
                save.WithName("LodgeSave").WithSummary("Save the own lodge's slots")
                    .WithDescription("Sets the lodge's `name`, `animal_slots` and `weapon_slots` on its stored rows (a key the body lacks stays); the answer is 200 with no body. "
                                     + "`weapon_slots` is not stored, and the stored ones stay, when the lodge's layout has a gun rack the account does not own. "
                                     + "400 for a body that is not as shown, 404 for a lodge the account has not. Also at `/v1/game/user/lodges/<id>` (the current build).")
                    .PathParams(("id", "lodge id")).Body<LodgeSlotsBody>("text/plain").Produces(200, contentType: "text/plain");
                settings.WithName("LodgeSettings").WithSummary("Save the own lodge's name, lock and style")
                    .WithDescription("Statuses as LodgeSave. Also at `/v1/game/user/lodges/<id>/settings` (the current build).")
                    .PathParams(("id", "lodge id")).Body<LodgeSettingsBody>("text/plain").Produces(200, contentType: "text/plain");
                hide.WithName("TrophyHide").WithSummary("Show or hide one of the own trophies")
                    .WithDescription("`{hidden}`: a hidden trophy is left out of the public views that list restored `Trophy/list` rows (Trophy/list of another player, the profile page's trophies); the player's own lists keep it. "
                                     + "Restored rows, animals of a restored lodge and harvests made here alike (a harvest's flag is kept, though no public view lists the harvests); 404 for a trophy the account has not. Also at `/v1/game/user/trophies/<id>` (the current build).")
                    .PathParams(("id", "trophy id")).Body<TrophyHiddenBody>("text/plain").Produces(200, contentType: "text/plain");
            }
            // the account's own loadouts (community server only): the game's page sends the save as JSON whatever its content type says; the new build reads the list as plain JSON
            var loadouts = Handle(game, r =>
            {
                var m = Loadouts.Match(r.Path);
                if (!s.Online || !m.Success || r.Method != (m.Groups[1].Success ? "PUT" : "GET"))
                    return null;
                if (s.Authenticate(r.Tokens(), r.Ip) is not { } a)
                    return Denied(game, r);
                List<(string, string)> type = [("Content-Type", r.Host == game.Apiv2 ? "application/vnd.game_data.user.loadout+json; type=collection" : "application/json"), .. Cors(r.Header)];
                if (!m.Groups[1].Success)
                    return new(200, type, s.LoadoutsReply(a), "state");
                var (status, body) = long.TryParse(m.Groups[1].Value, out var id) ? s.SaveLoadout(a, id, r.Body) : (404, []);
                return status == 200 ? new(200, type, body, "state") : Rejected(game, r, status);
            });
            apiv2.MapGet("/game/user/loadout", loadouts).WithName("Loadouts").WithSummary("The own loadouts, ascending by id")
                 .WithDescription("`[{name, color, items: [{slot_id, item_id, item_guid}], id}]`: the loadouts of a restore (under new ids) and those bought here, as saved since. "
                                  + "`item_guid` is set for the dog only. Needs the player's token (401 without). Also at `/v1/game/user/loadout` (the current build, plain `application/json`).")
                 .Produces(200, contentType: "application/vnd.game_data.user.loadout+json; type=collection");
            apiv2.MapPut("/game/user/loadout/{id}", loadouts).WithName("LoadoutSave").WithSummary("Save one of the own loadouts")
                 .WithDescription("Replaces `name` (2 to 50 characters), `color` (0 to 11) and `items` of the loadout; the body is read as JSON whatever its content type. The answer is 200 with the saved loadout; "
                                  + "400 for a body that is not as shown (name, color, no list of at most 200 items), 404 for a loadout the account has not. An entry that is not as shown (a slot of 1 or more but not 23, an `item_id` of 0 or more, an `item_guid` absent, null or 1 or more, an object) is left out of the save. The inventory is not touched. Also at `/v1/game/user/loadout/<id>` (the current build).")
                 .PathParams(("id", "loadout id")).Body<LoadoutBody>("text/plain").Produces(200, contentType: "application/vnd.game_data.user.loadout+json; type=collection");
            api.MapGet("/v1/game/user/loadout", loadouts).ExcludeFromDescription();  // the current build's paths of the same calls
            api.MapPut("/v1/game/user/loadout/{id}", loadouts).ExcludeFromDescription();
            apiv2.MapGet("/game/user/{id}/profile", userProfile).WithName("UserProfile").WithSummary("A player's profile page header, by user id")
                 .WithDescription("`{background, ribbon, hunterscore, earned_achievements}` of the player himself or one he may see (his friends, whoever a board shows him), with his token (`background` "
                                  + "as its backup had it, else null; `ribbon` by the share of the achievements earned, as `GET /hunters/<handle>`); 404 without a token, for anyone else and for a user id that is unknown or banned. Also at `/v1/game/user/<id>/profile` (the current build).")
                 .PathParams(("id", "user id")).Produces(200, contentType: "application/vnd.game_data.user.profile+json").Produces(404, contentType: "application/vnd.goa.error");
            apiv2.MapGet("/game/user/{id}/ranks", userRanks).WithName("UserRanks").WithSummary("A player's ranks, by user id")
                 .WithDescription("`[{id, category_id, value}]`, one per rank row of the facts file (`category_id` 1 animals, 2 weapons, 3 collectables), `value` the ethical kills "
                                  + "or pickups from the account's statistics (restored plus server hunts, the open one so far) as the hunterscore counts them, before its cap; "
                                  + "with a player's token, for himself or one he may see (as UserProfile); 404 for anyone else, without a token, and for a user id that is unknown, banned or the recorded player's. Also at `/v1/game/user/<id>/ranks` (the current build).")
                 .PathParams(("id", "user id")).Produces(200, contentType: "application/vnd.game_data.user.rank+json; type=collection").Produces(404, contentType: "application/vnd.goa.error");

            var web = Group(app, game.Web, "Website (web_host)");
            web.MapGet("/user/{handle}/score/", Handle(game, r =>
                {
                    if (r.Method != "GET" || !ScorePath.IsMatch(r.Path))
                        return null;
                    // a score sheet is a player's data: for a signed-in player (the session cookie) or the game (its token), as the website's /hunters/ routes
                    if (SignIn.Session(s.Store, r.Header("Cookie")) is null && s.Authenticate(r.Tokens(), r.Ip) is null)
                        return new(401, [("Content-Type", "application/json"), ("Cache-Control", "no-store")], """{"status": "signed_out", "message": "Sign in first."}"""u8.ToArray(), "state");
                    var killId = Py.ParseQs(r.Query).TryGetValue("id", out var ids) ? ids[0] : "";
                    var handle = Uri.UnescapeDataString(r.Path.Split('/')[2]);  // the page of this player's kill: kill ids are per account
                    if (!Py.IsDigit(killId) || !long.TryParse(killId, out var kid) || s.PublicAccount(handle) is not { } account)
                        return null;
                    // a page of a player's data: counted in the reader's read limit (State.ReadAllowed), as the website's /hunters/ routes
                    if ((SignIn.CookieOf(r.Header("Cookie") ?? "", SignIn.SessionCookie) is { } cookie ? s.Store.ResolveWebSession(cookie) : s.Authenticate(r.Tokens(), r.Ip)) is { } reader && !s.ReadAllowed(reader))
                        return new(429, [("Content-Type", "application/json"), ("Cache-Control", "no-store")], """{"status": "rate_limited", "message": "Too many reads: wait a minute."}"""u8.ToArray(), "state");
                    if (s.SavedScorePage(account, kid) is { } saved)  // a restored kill's page comes from a backup zip: nothing in it may run on this host
                        return new(200, [("Content-Type", "text/html"), ("Content-Security-Policy", "sandbox")], saved, "state");
                    var page = s.ScorePageReply(account, kid);
                    return Has(page) ? new(200, [("Content-Type", "text/html")], page!, "state") : null;
                }))
               .WithName("ScorePage").WithSummary("Kill details page of a kill")
               .WithDescription("Shots, weight, wound time, integrity, location and the worked score sheet, rendered as an HTML page; for a kill a restore brought, the page its backup saved (sent with a sandbox policy). "
                                + "For a signed-in player (the `hr_session` cookie) or the game (its token); 401 `signed_out` otherwise.")
               .PathParams(("handle", "player handle (any)")).QueryParams(("id", "kill id"))
               .Produces(200, contentType: "text/html").Produces(401, contentType: "application/json");
        }

        app.MapFallback("/{**path}", Handle(game, _ => null)).ExcludeFromDescription();  // archives, mirror, empty replies, misses
    }

    /// <summary>A crash host request: its fatal and error reports are kept for the account that sent them (<see cref="CrashReports"/>); the game gets its 204 whatever happens here.</summary>
    static void KeepCrashReports(Store store, Req r)
    {
        try
        {
            CrashReports.Keep(store, r.Body, Store.Now());
        }
        catch (Exception e)  // anything a stranger's body can cause: the sink answers 204 whatever it was
        {
            Console.Error.WriteLine("crash report not kept: " + e.Message);
        }
    }

    const string Form = "application/x-www-form-urlencoded";

    /// <summary>Sends the 500 of a picture read that threw with `no-store`: a CDN may give an error on a `.jpg` path its own browser cache time (docs/deploy.md, Cloudflare). Rethrow after it, so the failure is logged and
    /// reported as any other. It is sent here because Kestrel drops the headers of a response that has not started when an exception leaves.</summary>
    internal static Task SendFailedReadAsync(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status500InternalServerError;
        response.Headers.CacheControl = "no-store";
        response.ContentLength = 0;
        return response.CompleteAsync();
    }

    static RouteGroupBuilder Group(WebApplication app, string host, string tag) =>
        app.MapGroup("/").RequireHost(host).WithGroupName("game").WithTags(tag);

    /// <summary>Answer with the handler, or fall back (<see cref="Game.Fallback"/>: archives, mirror, empty replies, misses) when it returns null; the links of the reply to the original's avatar host are this server's own (<see cref="Game.OwnAvatars"/>).</summary>
    static Func<HttpContext, Task<Reply>> Handle(Game game, Func<Req, Reply?> handle) => async ctx =>
    {
        var r = await Req.ReadAsync(ctx);
        try
        {
            return game.OwnAvatars(RangeGate(game, r) ?? handle(r) ?? game.Fallback(r));
        }
        catch (Exception e) when (r.Path == Replay.CONNECT)  // the game gets Kestrel's empty 500 and ends its start with 16002 (#1052): the only line of it
        {
            ctx.RequestServices.GetRequiredService<RequestLog>().ConnectFailed(r, e, Req.Elapsed(ctx));
            throw;
        }
    };

    /// <summary>What a request of a range session (State.Store.InRange) may reach: what it needs to start and to show its pages, none of which writes into the account. Everything else, a route added
    /// later included, is answered here as if it had done nothing; a start of a hunt or a tutorial is refused.</summary>
    static readonly HashSet<string> RangeRoutes =
    [
        Replay.CONNECT, Replay.JWT, Replay.OAUTH_TOKEN, Replay.ME, Replay.POLL, Replay.APPLICATION, Replay.APPLICATION_TOKEN, Replay.CLIENT_APPLICATION, Replay.AVATARS, Replay.DISCOUNTS,
    ];

    /// <summary>The reply of a start of a hunt, a hosted or joined game or a tutorial from a range game: the pages show `error_message` (else `message`) of a failed start.</summary>
    static readonly byte[] RangeStartRefused = Encoding.ASCII.GetBytes(
        """{"errorCode": 23, "message": "Close the game and start your hunt from the launcher.", "error_message": "Close the game and start your hunt from the launcher."}""");

    /// <summary>The one place a range session is kept out of the data, before any handler: the reply of a request of one that is not in <see cref="RangeRoutes"/>; null for every other request.</summary>
    static Reply? RangeGate(Game game, Req r)
    {
        // a banned address goes on to the handler, which answers it as for every other session
        if (game.State is not { } s || RangeRoutes.Contains(r.Path) || !s.Store.InRange(WithJsonToken(r)) || s.Ips.Banned(r.Ip)) return null;
        static Reply Json200(string body) => new(200, JsonAnyOrigin(), Encoding.ASCII.GetBytes(body), "state");
        return r.Path switch
        {
            Replay.HEARTBEAT => new(200, Json(), IdleHeartbeat, "state"),
            Replay.HEARTBEAT_SCENARIO or Replay.DISCONNECT => new(200, Json(), NoError, "state"),
            Replay.LAUNCH_START or Replay.LAUNCH_START_MP or Replay.LAUNCH_JOIN or Replay.START_SINGLE_PLAYER or Replay.START_TUTORIAL => new(200, JsonAnyOrigin(), RangeStartRefused, "state"),
            Replay.MOVE_MULTIPLE2 => Json200("null"),
            Replay.BUY or Replay.ACTIVATE_ITEM or Replay.REFILL_BARREL or Replay.DAILY_ACTIVATE => Json200("{\"success\": false}"),
            // a lodge page of the range game: its inventory is the lent one, so it shows no lodge and no trophy of the player's, and a save of one is taken and dropped
            _ when r.Method == "GET" && (OwnLodges.IsMatch(r.Path) || TrophyList.IsMatch(r.Path) || Lodges.Match(r.Path) is { Success: true } m && !m.Groups[2].Success)
                => new(200, [("Content-Type", "application/json"), .. Cors(r.Header)], "[]"u8.ToArray(), "state"),
            _ when r.Method is "PUT" or "POST" && (LodgeEdit.IsMatch(r.Path) || TrophyEdit.IsMatch(r.Path)) => new(200, [("Content-Type", "text/plain"), .. Cors(r.Header)], [], "state"),
            _ => game.Fallback(r),
        };
    }

    /// <summary>The reply of a session start: `{session_id, network_id}` and the two launch cookies, which the launcher reads from either path. The session is issued under the request's token
    /// (<see cref="Store.AddTokenUnder"/>; offline, none) and `then` runs only once it is: a Sign out everywhere that ended the token meanwhile gets the expired-token reply. It carries the launch of that token:
    /// a hunt or a tutorial started in a running game is part of that game's run (the 🎮 alert counts runs by launch), and the uploader's tokens made from its session end with the run's 7 days, as the run's own refresh token does;
    /// a new launch only when the token has none.</summary>
    static Reply LaunchSession(Game game, Req r, long account, Store.Credential? under, Action<string> then)
    {
        var store = game.State!.Store;
        if (store.CreateTokenUnder(under, account, Lifetimes.Session, launch: store.LaunchOf(under) ?? Store.NewLaunch()) is not { } session) return Denied(game, r);
        then(session);
        var network = 7_000_000_000L + RandomNumberGenerator.GetInt32(1_000_000_000);
        List<(string, string)> headers = [.. JsonAnyOrigin()];
        foreach (var path in new[] { "/", START_SINGLE_PLAYER[..(START_SINGLE_PLAYER.LastIndexOf('/') + 1)] })
            headers.AddRange([("Set-Cookie", $"{ProtocolLiterals.LaunchSessionCookie}={session}; Path={path}; SameSite=lax; Secure"),
                              ("Set-Cookie", $"{ProtocolLiterals.LaunchNetworkCookie}={network}; Path={path}; SameSite=lax; Secure")]);
        return new(200, headers, Py.DumpBytes(new JsonObject { ["session_id"] = session, ["network_id"] = network }), "state");
    }

    /// <summary>A reply with <see cref="Reply.HeldFor"/> (a `429` of the photo upload) is not sent at once: the request is held and handled again about every 100 ms (on no thread in between; each try may wait 20 ms for the picture lock) until the handler takes it or <see cref="State.UploadWait"/> is over.</summary>
    static Func<HttpContext, Task<Reply>> WhileBusy(Game game, Func<HttpContext, Task<Reply>> handle) => async ctx =>
    {
        var reply = await handle(ctx);
        if (reply.HeldFor is not { } account || game.State is not { } state || !state.HoldUpload(account)) return reply;
        try
        {
            var stopping = ctx.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            var until = Environment.TickCount64 + (long)state.UploadWait.TotalMilliseconds;
            while (reply.HeldFor is not null && Environment.TickCount64 < until && !stopping.IsCancellationRequested && !ctx.RequestAborted.IsCancellationRequested)
            {
                await Task.Delay(100);
                reply = await handle(ctx);
            }
            return reply;
        }
        finally
        {
            state.ReleaseUpload(account);
        }
    };

    /// <summary>A POST endpoint that answers only exactly this raw path: routing alone also matches other cases, a
    /// trailing slash, percent-encodings and dot segments. `cap`: a body over its `Max` gets 413 with the JSON `TooLarge`, unread (the request is logged without it); otherwise the limit is set, so a chunked one stops there too.</summary>
    static RouteHandlerBuilder MapExactPost(this RouteGroupBuilder group, Game game, string path, Func<Req, Reply?> handle, (long Max, byte[] TooLarge)? cap = null, bool waitsWhileBusy = false)
    {
        var exact = Handle(game, r => r.Method == "POST" && r.Path == path ? handle(r) : null);
        if (waitsWhileBusy) exact = WhileBusy(game, exact);
        if (cap is not { } c) return group.MapPost(path, exact);
        // typed, not a bare lambda: a lambda that returns a Task would bind to the RequestDelegate overload, which drops the reply
        Func<HttpContext, Task<Reply>> capped = ctx =>
        {
            if (!AccountApi.Oversized(ctx, c.Max)) return exact(ctx);
            AccountApi.NoBody(ctx);
            return Task.FromResult(new Reply(413, [("Content-Type", "application/json; charset=UTF-8")], c.TooLarge, "state"));
        };
        return group.MapPost(path, capped);
    }

    /// <summary>Counts one call of a write route (<see cref="State.WriteRetryAfter"/>): null, or past the account's cap the 429 `rate_limited` with its `Retry-After`.</summary>
    // "false" like a photo that is not the player's, at once, while a restore or delete of the account is at work
    static bool TryDeletePhoto(State state, long account, long photo)
    {
        try { return state.DeletePhoto(account, photo, request: true); }
        catch (AccountBusyException) { return false; }
    }

    static Reply? WriteLimited(State s, long account, State.Write route) => s.WriteRetryAfter(account, route) is var wait and > 0
        ? new(429, [("Content-Type", "application/json"), ("Cache-Control", "no-store"), ("Retry-After", wait.ToString(System.Globalization.CultureInfo.InvariantCulture))],
              Py.DumpBytes(new JsonObject { ["status"] = "rate_limited", ["message"] = wait > 60 ? "Too many requests today: wait until 00:00 UTC." : "Too many requests: wait a minute." }), "state")
        : null;

    /// <summary>Run a state endpoint for the account of the request's token; a token that is unknown, expired or banned,
    /// or any token from a banned address (<see cref="IpBans"/>), gets the expired-token reply (Denied), unless the state is offline, which answers it as the local account.
    /// tokens: the ones to try instead of the request's own (User/jwt carries its token in a JSON body).</summary>
    static Reply? Own(Game game, Req r, Func<long, Reply?> handle, IEnumerable<string>? tokens = null) => Own(game, r, (account, _) => handle(account), tokens);

    /// <summary><see cref="Own(Game,Req,Func{long,Reply?},IEnumerable{string}?)"/> with the credential the account was found by: what a game token made for the request is issued under (offline: none).</summary>
    static Reply? Own(Game game, Req r, Func<long, Store.Credential?, Reply?> handle, IEnumerable<string>? tokens = null) =>
        game.State!.AuthenticateUnder(tokens ?? r.Tokens(), r.Ip) is { } found ? handle(found.Account, found.Under) : Denied(game, r);

    /// <summary>The request's tokens and, when the body is JSON, its `oauth_access_token`.</summary>
    static IEnumerable<string> WithJsonToken(Req r)
    {
        foreach (var t in r.Tokens())
            yield return t;
        if ((r.Header("Content-Type") ?? "").Contains("json") && r.Body.Length is > 0 and < 4096)
        {
            JsonNode? body = null;
            try { body = JsonNode.Parse(r.Body); }
            catch (JsonException) { }
            if ((body as JsonObject)?["oauth_access_token"] is JsonValue v && v.TryGetValue<string>(out var token))
                yield return token;
        }
    }

    static string? FormValue(Req r, string name)
    {
        var form = Py.ParseQs(Encoding.UTF8.GetString(r.Body));
        return form.TryGetValue(name, out var v) ? v[0] : Py.ParseQs(r.Query).TryGetValue(name, out var q) ? q[0] : null;
    }

    /// <summary>The game's taxidermy body: `currency` (`gold` is em$, `silver` gm$) and, for a skull mount, `is_skull` true. JSON, or the form the current build's JSON becomes on its way here; null for anything else.</summary>
    static (string Product, string Currency)? TaxidermyRequest(byte[] body)
    {
        string? currency = null;
        var skull = false;
        try
        {
            if (JsonNode.Parse(body) is JsonObject json)
            {
                currency = json["currency"] is JsonValue c && c.TryGetValue<string>(out var text) ? text : null;
                skull = json["is_skull"] is JsonValue k && k.TryGetValue<bool>(out var flag) && flag;
            }
        }
        catch (JsonException)
        {
            var form = Py.ParseQs(Encoding.UTF8.GetString(body));
            currency = form.TryGetValue("currency", out var c) ? c[0] : null;
            skull = form.TryGetValue("is_skull", out var k) && k[0] is "true" or "True" or "1";
        }
        return currency?.ToLowerInvariant() switch { "gold" => (skull ? State.SKULL : State.TAXIDERMY, "em"), "silver" => (skull ? State.SKULL : State.TAXIDERMY, "gm"), _ => null };
    }

    /// <summary>The game's answer to a taxidermy: 200 with no body, else the status and `{error}`.</summary>
    // the game logs only a status outside 200 to 399 for this call, so a 200 without a body is its answer to a success
    static Reply TaxidermyReply(Req r, (int Status, string? Error) outcome) =>
        outcome.Status == 200 ? new(200, [("Content-Type", "text/plain"), .. Cors(r.Header)], [], "state")
        : new(outcome.Status, [("Content-Type", "application/json"), .. Cors(r.Header)], Py.DumpBytes(new JsonObject { ["error"] = outcome.Error }), "state");

    /// <summary>The old launcher's own calls to the game server, answered without any recording: nothing in them is
    /// read but their success. The Steam ticket of `token` is not checked, so it proves nothing about who calls. Checking one takes a Steam Web API key: Valve asks for the game publisher's, and one of its pages also allows
    /// an ordinary key on the public host, rate limited.</summary>
    static Reply? LauncherCall(Req r)
    {
        if (r.Path.Length <= ProtocolLiterals.LauncherBase.Length + 1) return null;
        var name = r.Path[(ProtocolLiterals.LauncherBase.Length + 1)..].Split('/')[0];
        var body = name switch
        {
            "token" => """{"err":0,"access_token":"none","refresh_token":"none","expires":0,"user_id":0,"account_id":0,"user_info":{"status":"ok","country":"","state":"","currency":"USD"}}""",
            "initialise" => """{"err":0,"user_handle":"","executable":"","size":0,"package":{"version":1,"current_version":1,"size":0,"size_as_string":"0 B","files":[]},"ftp":{"enabled":0,"ip":"","user_name":"","password":"","port":0,"flags":0}}""",
            "compatibleHardware" => """{"compatible":1,"err":0}""",
            "ping" => """{"err":0}""",
            _ => null,
        };
        return body is null ? null : new(200, Json(), Encoding.ASCII.GetBytes(body), "state");
    }

    /// <summary>splash/feed_data `{posts, splashes}`: no posts, the server's notice as the only splash.</summary>
    static Reply FeedData() =>
        new(200, JsonAnyOrigin(), Py.DumpBytes(new JsonObject { ["posts"] = new JsonArray(), ["splashes"] = JsonNode.Parse(SplashWithNotice(Py.DumpBytes(new JsonArray()))) }), "patch");

    /// <summary>One of the operator's data files (State.CatalogueFile, AvatarsFile, ChallengesFile) as the game gets it: the file's bytes, unchanged; null (the miss reply) without the file.</summary>
    static Reply? DataReply(byte[]? file) => file is null ? null : new(200, Json(), file, "data");

    /// <summary>The reply for a request without a valid token, in the shape of its host: the web API's error code 5
    /// (token expired, HTTP 200: the web client renews its token and retries), a 401 on the game API v2 and on the game
    /// server. ponytail: the game server's and the game client's own reply to an expired session is not known; err 1 is a guess.
    /// A banned or locked account gets this same reply on purpose: no other refusal the game understands is known.</summary>
    static Reply Denied(Game game, Req r) =>
        r.Host == game.Api ? new(200, JsonAnyOrigin(), "{\"errorCode\": 5, \"message\": \"token expired\"}"u8.ToArray(), "denied")
        : r.Host == game.Apiv2 ? new(401, [("Content-Type", "application/vnd.goa.error"), .. Cors(r.Header)],
            "{\"id\":\"server\",\"code\":\"unauthorized\",\"status\":401,\"detail\":\"token expired\"}"u8.ToArray(), "denied")
        : new(401, Json(), "{\"err\": 1}"u8.ToArray(), "denied");

    /// <summary>An edit the state refused (400: the body is not as expected, 404: no such record), in the shape of its host: the web API's
    /// error code (HTTP 200) or a goa error on the game API v2.</summary>
    static Reply Rejected(Game game, Req r, int status) =>
        r.Host == game.Api ? new(200, JsonAnyOrigin(), Encoding.UTF8.GetBytes($"{{\"errorCode\": {status}}}"), "state")
        : new(status, [("Content-Type", "application/vnd.goa.error"), .. Cors(r.Header)],
            Encoding.UTF8.GetBytes(status == 404 ? EmptyReplies.Missing : """{"id":"server","code":"bad_request","status":400,"detail":"bad request"}"""), "state");

    // ---- OpenAPI documentation (metadata only: requests are parsed by the handlers, never bound or content-type matched)

    /// <summary>Request body schema of an endpoint, for the OpenAPI document only.</summary>
    public sealed record BodyDoc(Type Type, string ContentType);

    /// <summary>A query or path parameter of an endpoint, for the OpenAPI document only.</summary>
    public sealed record ParamDoc(string Name, bool InPath, string Description);

    static RouteHandlerBuilder Body<T>(this RouteHandlerBuilder b, string contentType) => b.WithMetadata(new BodyDoc(typeof(T), contentType));

    internal static RouteHandlerBuilder QueryParams(this RouteHandlerBuilder b, params (string Name, string Description)[] parameters) =>
        b.WithMetadata([.. parameters.Select(p => new ParamDoc(p.Name, false, p.Description))]);

    static RouteHandlerBuilder PathParams(this RouteHandlerBuilder b, params (string Name, string Description)[] parameters) =>
        b.WithMetadata([.. parameters.Select(p => new ParamDoc(p.Name, true, p.Description))]);

    public sealed record HeartbeatRequest(
        [property: Description("Hunt events since the last heartbeat")] JsonElement[] events,
        [property: Description("Player position")] double xpos, double ypos, double zpos,
        [property: Description("0 stand, 1 crouch, 2 prone")] int pose,
        [property: Description("Game time of day")] double time_of_day, JsonElement weather, JsonElement ping_to_host, JsonElement player_positions);

    public sealed record HeartbeatReply(
        [property: Description("Queued updates: 3 toast, 6 trophy score, 7 collectable score, 10 items, 11 photo upload URL, 15 balance")] JsonElement[] updates,
        int err);

    public sealed record DisconnectRequest(int animals_killed, int animals_spotted, int animals_tracked,
        [property: Description("Metres walked this hunt")] int distance_travelled, int shots_fired, int shots_hit);

    public sealed record ConnectRequest(string client_version,
        [property: Description("Hardware: cpu, gpu, ram, resolution, driver…")] JsonElement g_data,
        [property: Description("1 when the client reports a suspicious DLL")] int suspicious_dll);

    public sealed record ErrReply(int err);

    public sealed record MoveMultiple2Form(
        [property: Description("JSON list `[{item_guid, slot_id}]`; item_guid is a guid or a clonedItems placeholder")] string mapping,
        [property: Description("JSON list `[{item_guid: \"new_item_<ts>\", item_id}]`: stacks to create, once per placeholder")] string clonedItems,
        string? oauth_access_token);

    public sealed record BuyForm(long item_id,
        [property: Description("Count (usually 1); the game sends none, which is 1")] long? amount,
        [property: Description("`GOLD` (em, the store's price) or `SILVER` (gm, any case: the game sends `gold`/`silver`; catalogue `silver_price`, else 17 × `price`); a `store_sales` sale lowers the price of the currencies it names")] string wallet,
        string? oauth_access_token);

    public sealed record ActivateForm(long item_id, string? oauth_access_token);

    public sealed record RefillBarrelReply([property: Description("Price charged: 0 for a refill pack, absent on failure")] double? price, bool success,
        [property: Description("The feeder's `start_attr_ts`, `bait_attractiveness`, `feeder_status`, `bait_amount`, `start_bait_ts` and `bait_amount_org`; absent on failure")] JsonObject? metadata);

    public sealed record RefillBarrelRequest([property: Description("The feeder's item guid")] long barrel_id, [property: Description("`pack`, `gold` or `silver`")] string currency,
        [property: Description("Fill up to this amount, at most 50")] long max_amount, string? oauth_access_token);

    public sealed record BuyReply([property: Description("Price charged, absent on failure")] double? price, bool success);

    public sealed record StartMpForm(
        [property: Description("Start location id (a lodge), or the guid of a placed tent")] long start,
        [property: Description("`LODGE`, or a placed tent's define (`TENT`, `TENT06` ...): then `start` is the tent's guid")] string loctype, long reserve,
        [property: Description("Start time of day, minutes")] long time,
        [property: Description("The session's name, up to 25 characters; default `<handle>'s game`")] string? name,
        [property: Description("Up to 255 characters")] string? description,
        [property: Description("0: friends only; anything else: anyone")] long? public_game, long? free_players,
        [property: Description("Hunterscore range of the players who may join")] long? hs_min, long? hs_max,
        [property: Description("Up to 20 characters; none: open")] string? password,
        [property: Description("2 to 8; default 8")] long? max_players,
        long loadout_id, string? oauth_access_token);

    public sealed record JoinForm(
        [property: Description("Start location id (a lodge), or the guid of a placed tent, in the session's reserve")] long start, string loctype,
        [property: Description("An `id` of Network/list")] long network_id, long? time, long loadout_id, string? password, string? oauth_access_token);
    public sealed record MapLocationsForm(long? network_id, long? reserve, string? oauth_access_token);

    public sealed record LaunchStartForm(
        [property: Description("Start location id (a lodge), or the guid of a placed tent")] long start,
        [property: Description("`LODGE`, or a placed tent's define (`TENT`, `TENT06` ...): then `start` is the tent's guid")] string loctype, long reserve,
        [property: Description("Start time of day, minutes")] long time,
        [property: Description("One of the account's loadouts, put on before the connect; 0: the equipment last saved")] long loadout_id, string? oauth_access_token);

    public sealed record UserForm(long user_id, string? oauth_access_token);
    public sealed record PersonalForm(long user_id, long season_no, string? oauth_access_token);
    public sealed record FriendForm(long friend_user_id, string? oauth_access_token);
    public sealed record BanForm(long banned_user_id, string? oauth_access_token);
    public sealed record FriendsListForm(long user_id, long? offset, long? limit);

    public sealed record AnimalSlot(long slot_id, long? trophy_id, long? pose_id, double rotation, [property: Description("The texture's name, \"\" for none")] string? base_texture, bool is_skull);
    public sealed record WeaponSlot(long slot_id, long? weapon_id, double rotation);
    public sealed record LodgeSlotsBody(string name, AnimalSlot[] animal_slots, WeaponSlot[] weapon_slots);
    public sealed record LodgeSettingsBody(string name, bool locked, long? style_id);
    public sealed record TrophyHiddenBody(bool hidden);
    public sealed record LoadoutItemBody(long slot_id, long item_id, [property: Description("The dog's guid (slot 29) only, else absent or null")] long? item_guid);
    public sealed record LoadoutBody(string name, long color, LoadoutItemBody[] items);

    public sealed record HostnameForm([property: Description("The player's handle (any case)")] string hostname);

    public sealed record ExpeditionListForm(long user_id, long limit, long offset);

    public sealed record ExpeditionForm(long user_id, string? oauth_access_token, long? expedition_id);

    public sealed record StartSinglePlayerForm(
        [property: Description("Start time of day, minutes")] long time,
        [property: Description("One of the account's loadouts, put on before the connect; 0: the equipment last saved")] long loadout_id,
        [property: Description("Start location id (a lodge)")] long lodge_id, long reserve, string? oauth_access_token);

    public sealed record StartTutorialForm(long tutorial_id, long loadout_id, string? oauth_access_token);

    public sealed record LangForm(string lang);

    public sealed record TokenForm(string? oauth_access_token);

    public sealed record BoardTypeForm([property: Description("1 score, 2 range")] long type, string? oauth_access_token);
    public sealed record BoardDetailsForm([property: Description("1 score, 2 range")] long type, [property: Description("Species id")] long species, string? oauth_access_token);
    public sealed record SeasonNoForm([property: Description("Season number; default the one before the current")] long? season_no, string? oauth_access_token);

    public sealed record SkillNumbers(
        [property: Description("Weapon id → level plus fraction")] Dictionary<string, double> weapon,
        [property: Description("By species id")] double[] tracking,
        [property: Description("By species id")] double[] spotting);
}
