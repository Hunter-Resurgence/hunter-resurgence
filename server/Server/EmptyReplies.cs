// The empty replies of the per-player endpoints of the game hosts: what a community server answers where the player state has no handler or
// the handler has nothing to say (the shape the client reads, with nobody's data in it). A request this table does not list gets the host's miss reply
// (Replay.Game.Fallback). The table is the only place that decides.
using System.Text.RegularExpressions;

namespace Resurgence.Server;

public static class EmptyReplies
{
    /// <summary>host: api or apiv2; path: a case-insensitive regex matching the whole path; `Empty` is the body of the empty reply (with Status and ContentType).</summary>
    public sealed record Rule(string Host, string Path, string Empty, int Status = 200, string ContentType = "application/json")
    {
        internal readonly Regex Pattern = new($@"\A(?:{Path})\z", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
    }

    // the empty shape of Me/me: the keys the client reads, with the value kind of each (State.MeReply fills the account's own)
    const string MeShape = """
        {"id": 0, "uuid": "", "handle": "", "hostname": "", "avatar": "", "gender": 0, "locale": "", "timezone": "", "continent": "",
         "country": "", "rank": 0, "hunterscore": 0, "ems": 0, "gms": 0, "membershipType": "", "membershipTitle": "", "memberSince": 0,
         "membershipExpires": 0, "licenseAccepted": 0, "user_group": 0, "user_services": {}, "items": {}, "worlditems": [],
         "records": {}, "friend_requests": 0, "unread_messages": 0}
        """;

    const string Stats = """{"duration": 0, "distance": 0, "data": {"collectables": {}, "weapon": {}, "animal": {}, "daily_missions": {}}}""";
    const string HandlerError = """{"error": 1, "code": "handlerError"}""";
    public const string Missing = """{"id":"server","code":"not_found","status":404,"detail":"not found"}""";
    const string Nothing = """{"id": 0, "define": "", "name": "", "scoretype": 0, "total": 0, "position": null, "records": []}""";

    static Rule Own(string path, string empty) => new("api", "/v1/" + path, empty);

    /// <summary>Every per-player endpoint with an empty reply, answered from the database where the state has a handler (State.*Reply).</summary>
    public static readonly IReadOnlyList<Rule> Rules =
    [
        Own("Me/me", MeShape),
        Own("Me/poll", """{"counter": 0, "unread_messages": 0, "avatar": "", "ems": 0, "gms": 0, "friend_requests": 0, "campaign_stylesheet": false, "community_campaign_stylesheet": false, "active_campaign": false, "last_hunt_update_ts": 0}"""),
        Own("Me/friends", """{"friends": [], "requests": [], "pending": [], "requestCount": 0, "friendCount": 0}"""),
        Own("Me/accept_license", "true"),  // the license is accepted on every new account
        Own("User/friendslist", """{"total": 0, "friends": []}"""),
        Own("User/ban_player", "true"),
        Own("Friend/(add|remove)", "false"),
        Own("Network/list", "[]"),  // the open multiplayer sessions: a community server answers them from its own (State.NetworkListReply), a local one has none
        Own("Expedition/list", """{"total": 0, "has_more": false, "expeditions": []}"""),
        Own("Expedition/animal", "null"),
        Own("Public_user/expedition", "null"),
        Own("Public_user/getByHostname", "null"),
        Own("Inventory/list", "[]"),
        Own("Inventory/dict", "{}"),
        Own("Application/discounts", "[]"),  // the operator's sales (State.DiscountsReply)
        Own("Inventory/refillBarrel", """{"success": false}"""),
        Own("Skill/list", """{"weapon": {}, "tracking": [], "spotting": []}"""),
        Own("Statistics/total", Stats),
        Own("Achievement/stats", "[]"),
        Own("Trophy/list", """{"total": 0, "trophies": []}"""),
        Own("Gallery/list", """{"photos": [], "total": 0}"""),
        Own("Gallery/delete", "false"),
        Own("Chat/get_message_settings", """{"receive_private_messages": 0}"""),
        Own("Chat/message", HandlerError),
        Own("Launch/tutorial", HandlerError),  // the launcher starts a tutorial with session/start_tutorial; this old path hands out no tokens
        Own("Wallet/(bank_transactions|silver_transactions|transactions)", "[]"),
        Own("Wallet/spent", """{"spent": 0.0, "silver_spent": 0.0}"""),
        Own("Mission/missions", """{"active": [], "completed": [], "available": [], "states": {}}"""),  // without a catalogue file there are no missions
        Own("Game/user/loadout", "[]"),  // the loadouts: none here; a community server answers its own (State.LoadoutsReply, GameApi)
        Own("Mission/(activate|activate_all_available|update_automatic_activation|update_activate_only_favourite|update_hide_completed_favourite|update_favourite|update_only_this_reserve)", "false"),
        Own("Daily_Mission/get_daily_missions_calendar",
            """{"is_frozen": 1, "broken_streak_info": {"has_broken_streak": false, "streak_larger": 0}, "calendar": []}"""),
        Own("Daily_Mission/activate_user_progress", """{"success": false}"""),
        Own("Challenge/get_user_challenges", "{}"),
        Own("Leaderboard/personal", """{"status": "done", "data": []}"""),
        Own("Leaderboard/current_personal", "[]"),
        Own("Competition/join", "false"),  // the in-game competition pages stay empty; the operator's competitions (setting `competitions`) run on the website and launcher
        Own("Page_content/(competition_states|list_competitions|leaderboards_all)", "[]"),
        Own("Page_content/competitions_new", """{"info": [], "entrants_total": 0, "entrants": [], "competitions": [], "competitions_total": 0}"""),
        Own("Page_content/hunterscores", """{"total": 0, "records": []}"""),
        Own("Page_content/leaderboard_details", Nothing),
        Own("Page_content/(leaderboards_hall_of_fame|list_community_league_competitions|competition_community_league_states)", "[]"),
        Own("Page_content/list_previous_competitions", """{"total": 0, "competitions": []}"""),
        Own("Page_content/minigames_list", """{"total": 0, "position": null, "records": []}"""),
        Own("Recruit/get_recruits", "[]"),
        new("apiv2", "/game/user/backgrounds", "[]"),
        new("apiv2", "/game/user/leaderboards/antlers/(single|double)/all", "[]"),
        new("apiv2", "/game/user/loadout", "[]", ContentType: "application/vnd.game_data.user.loadout+json; type=collection"),
        new("apiv2", @"/game/user/\d+/profile", """{"earned_achievements": 0, "hunterscore": 0}""", ContentType: "application/vnd.game_data.user.profile+json"),
        new("apiv2", @"/game/user/\d+/ranks", "[]", ContentType: "application/vnd.game_data.user.rank+json; type=collection"),
        new("apiv2", @"/game/user/harvest/\d+(/taxidermize)?", Missing, 404, "application/vnd.goa.error"),
        new("apiv2", "/game/user/trophies", "[]"),
        new("apiv2", @"/game/user/\d+/lodges", "[]", ContentType: "application/vnd.game.user.trophy_lodge.lodge+json; type=collection"),
        new("apiv2", @"/game/user/\d+/lodges/\d+", Missing, 404, "application/vnd.goa.error"),
    ];

    /// <summary>The rule of a request: the first that matches its host and path, or null. The website's `/v1/` paths are the
    /// web API's (any case).</summary>
    public static Rule? Find(Replay.Game game, Req r)
    {
        var host = r.Host == game.Api || (r.Host == game.Web || r.Host == game.GameWeb) && r.Path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase) ? "api" : r.Host == game.Apiv2 ? "apiv2" : null;
        return host is null ? null : Rules.FirstOrDefault(x => x.Host == host && x.Pattern.IsMatch(r.Path));
    }
}
