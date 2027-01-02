namespace Resurgence.Services;

/// <summary>What the community server serves under <c>/account/</c> to the website's own server and, on the public domain, to the launcher and the backup tool: the session cookie of <see cref="ServerSessionApi"/> authenticates all of them.</summary>
public static class ServerAccountApi
{
    /// <summary>GET: <c>{restoredUserId, review: [{ts, note}]}</c>. POST with <c>X-Requested-With</c> to <c>/start</c>: <c>{status: started, id}</c>, then each part of at most
    /// <see cref="PartBytes"/> to <c>/&lt;id&gt;/&lt;part&gt;</c> (<c>{status: received}</c>), then <c>/&lt;id&gt;/finish</c>: <c>{status, message, report}</c>.</summary>
    public const string Restore = "/account/restore";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>confirm=delete</c>: deletes the account and all its data.</summary>
    public const string Delete = "/account/delete";
    /// <summary>GET with the cookie: <c>{enabled, claimed: null | {state, handle, ts}}</c>; with <c>?name=</c>: <c>{found, handle, hunterscore, items, trophies, lodges, skills, statistics, achievements, nameFree}</c> or 429 for more than 5 searches a day.
    /// POST with <c>X-Requested-With</c> to <c>/claim</c> and the form <c>name</c> (the old name), <c>old_name</c> (1 or 0), <c>confirm=overwrite</c>: <c>{status, message}</c>.</summary>
    public const string Archive = "/account/archive";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>id</c>, <c>count</c>, <c>wallet</c> (<c>GOLD</c> or <c>SILVER</c>), <c>bundle=1</c> for a bundle: buys with em$ or gm$ at the store's price; 200 <c>{status, ems}</c>
    /// (<c>gms</c> for gm$), or 409 for something not for sale or a balance too low.</summary>
    public const string Buy = "/account/buy";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>guid</c> (<see cref="ServerInventoryItem.Guid"/>): sells the copy back for part of its price (its <see cref="ServerInventoryItem.Sell"/>); 200 <c>{status, currency, refund, balance}</c>,
    /// or 409 with the reason in <c>status</c> for a copy that cannot be sold.</summary>
    public const string Sell = "/account/sell";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>session</c> (a token of the launch URL of the game that exited): ends the player's own open hunt now, while that launch is still the account's latest (the launcher calls it once the game it started has exited); 200 <c>{status: ended|none}</c>.</summary>
    public const string HuntEnd = "/account/hunt/end";
    /// <summary>GET with the cookie: 200 <see cref="ServerFriends"/> (the friends, the requests and the pending requests of the player); POST with <c>X-Requested-With</c> to
    /// <c>/add</c> (asks, or accepts the other's request) or <c>/remove</c> (declines, cancels or removes) and the form <c>handle</c>: 200, or 404 for a handle that is not another player.</summary>
    public const string Friends = "/account/friends";
    /// <summary>GET with the cookie and <c>?text=</c>: 200 <see cref="ServerPlayers"/>, the players whose handle contains the text.</summary>
    public const string FriendSearch = "/account/friends/search";
    /// <summary>GET with the cookie: 200 <see cref="ServerGameBans"/>, the players the player banned from their multiplayer games, the latest first; POST with <c>X-Requested-With</c> to <c>/unban</c> and the form <c>handle</c>:
    /// 200 once lifted, or 404 for a handle the player has not banned.</summary>
    public const string Bans = "/account/bans";
    /// <summary>GET with the cookie: 200 <see cref="ServerDevices"/>, the player's cookie sessions; POST with <c>X-Requested-With</c> to <c>/revoke</c> and the form <c>id</c>: 200 once ended, 404 for an id that is none of the player's;
    /// POST to <c>/signout-all</c>: 200 once every cookie session and game token of the player is ended.</summary>
    public const string Devices = "/account/devices";
    /// <summary>GET with the cookie: 200 the player's missions (<see cref="ServerMissions"/>), or 404 for a server without missions; POST with <c>X-Requested-With</c> to <c>/&lt;call&gt;</c>
    /// (<c>activate</c> and <c>mission_id</c>, <c>activate_all_available</c>, <c>update_automatic_activation</c> and <c>auto_mission_activate</c>, <c>update_activate_only_favourite</c> and
    /// <c>activate_only_favourite</c>, <c>update_hide_completed_favourite</c> and <c>hide_completed_favourite</c> as <c>true</c> or <c>false</c>, <c>update_favourite</c> with <c>group_id</c> and <c>is_favourite</c>): 200, or 409 for a mission that is not available.</summary>
    public const string Missions = "/account/missions";
    /// <summary>GET with the cookie: 200 the player's daily missions page (<see cref="ServerDaily"/>), or 404 for a server without daily missions; POST with <c>X-Requested-With</c> to <c>/resume</c>:
    /// 200 once a Resume Streak card is used up and the broken streak goes on, 409 (nothing used) without a resumable streak or a card.</summary>
    public const string DailyMissions = "/account/missions/daily";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>id</c>: deletes a photo of the player's own gallery; 200, or 404 for one that is not theirs.</summary>
    public const string GalleryDelete = "/account/gallery/delete";
    /// <summary>GET with the cookie: 200 with the player's own gallery as a zip of its pictures.</summary>
    public const string GalleryZip = "/account/gallery/zip";
    /// <summary>GET with the cookie: 200 <see cref="ServerConversations"/>, the player's own conversations (the server's notices, the messages between friends and the restored ones of players who are on the server).</summary>
    public const string Messages = "/account/messages";
    /// <summary>GET with the cookie and <c>?handle=</c>: 200 <see cref="ServerThread"/>, one of the conversations newest first, or 404 for a handle that is none of them.</summary>
    public const string MessagesThread = "/account/messages/thread";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>handle</c>: the player opened that conversation, the server marks its notices and the messages a player sent read; 200, or 404 for a handle that is none of them.</summary>
    public const string MessagesRead = "/account/messages/read";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>handle</c>, <c>text</c>: a message to a friend; 200, also when the friend blocked the sender (nothing is delivered). A refusal has its reason in the body's <c>status</c>:
    /// <c>no_user</c>, <c>self</c>, <c>not_friend</c>, <c>empty</c>, <c>too_long</c> or <c>rate_limited</c>.</summary>
    public const string MessagesSend = "/account/messages/send";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>handle</c>, <c>on</c> (<c>0</c> lifts the block): what the player sends is dropped; 200, or 404 for a handle that is not another player.</summary>
    public const string MessagesBlock = "/account/messages/block";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>id</c> (<see cref="ServerMessage.Id"/>): the operator keeps the text of that message; 200, or 404 for one the player did not receive.</summary>
    public const string MessagesReport = "/account/messages/report";
    /// <summary>GET with the cookie: 200 <see cref="ServerAvatars"/>.</summary>
    public const string AvatarChoices = "/account/avatars";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>id</c> (an id of <see cref="ServerAvatars.Ids"/>, <c>imported</c> or <c>ingame</c>): chooses the player's avatar, 200 <see cref="ServerAvatars"/>, or 404 for an id that is none of the choices.</summary>
    public const string SetAvatar = "/account/avatar";
    /// <summary>GET with the cookie: 200 <see cref="ServerHeaders"/>, the profile header pictures the player has unlocked and the one chosen.</summary>
    public const string HeaderChoices = "/account/headers";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>file</c> (a <see cref="ServerHeaderPicture.File"/>, or empty for the default one): chooses the profile header picture, 200 <see cref="ServerHeaders"/>, or 404 for a file that is not unlocked.</summary>
    public const string SetHeader = "/account/header";
    /// <summary>GET with the cookie: <c>/ems</c> and <c>/gms</c> (query <c>offset</c>) 200 a page of <see cref="ServerWalletRow"/>, newest first, 50 at most; <c>/spent</c> 200 <see cref="ServerSpent"/>.</summary>
    public const string Wallet = "/account/wallet";
    /// <summary><c>/account/harvests/&lt;kill&gt;/taxidermize</c>: POST with <c>X-Requested-With</c> and the JSON <c>{"product": "taxidermy"|"skull", "currency": "ems"|"gms"}</c> buys the taxidermy or the skull
    /// mount of the player's own harvest: 200 <see cref="ServerTaxidermized"/>; 402 <c>{"error": "not_enough", "currency"}</c>; 409 <c>{"error": "already"}</c>; 410 <c>{"error": "too_late"}</c>; 404 for a harvest that is not theirs, unknown or restored; 400 for a bad body.</summary>
    public const string Harvests = "/account/harvests";
    public const string TaxidermizeSuffix = "/taxidermize";
    /// <summary>GET with the cookie: 200 the player's saved loadouts, <see cref="ServerLoadout"/>, ascending by id.</summary>
    public const string Loadouts = "/account/loadouts";
    /// <summary>GET with the cookie: 200 <see cref="ServerEvents"/>, whether the player plays seasonal events, whether the setting is locked and the event that runs now; POST with <c>X-Requested-With</c> and the form <c>play=1</c> or <c>play=0</c>: stores the setting, 200 like the GET, or 409 <c>locked</c> while the event has no opt-out.</summary>
    public const string Events = "/account/events";
    /// <summary>GET with the cookie: 200 <see cref="ServerAddons"/>, the add-ons the server offers and the player's switches; POST with <c>X-Requested-With</c> and the form <c>id=</c> and <c>on=1</c> or <c>on=0</c>: stores one, 200, or 400 for an add-on not offered. An older server answers 404.</summary>
    public const string Addons = "/account/addons";
    /// <summary>POST with <c>X-Requested-With</c> and the form <c>use_imperial=1</c> or <c>use_imperial=0</c>: stores the player's units on the account (the game's <c>account.use_imperial</c>, <see cref="ServerAccount.Imperial"/>), 200; or the form <c>time_zone=Europe/Paris</c> (empty: the browser's): stores the time zone of the pages' times (<see cref="ServerAccount.TimeZone"/>).</summary>
    public const string Settings = "/account/settings";
    /// <summary>GET with the cookie: 200 the player's harvest card, <see cref="HarvestCardSettings"/> (camelCase JSON; the default card until one is saved); POST with <c>X-Requested-With</c> and the form <c>card=</c> the settings as JSON (400 for anything else than the exact shape), or <c>reset=1</c>: stores or clears it, 200 like the GET.</summary>
    public const string HarvestCard = "/account/harvest-card";
    /// <summary>GET with the cookie: 200 <c>{"post": true}</c>, whether the player's notable trophy shots are posted to Discord (true until turned off); POST with <c>X-Requested-With</c> and the form <c>post=1</c> or <c>post=0</c>: stores it, 200 like the GET.</summary>
    public const string TrophyFeed = "/account/trophy-feed";
    /// <summary>GET with the cookie: 200 <see cref="ServerNameChange"/>; POST with <c>X-Requested-With</c> and the form <c>handle</c> (and <c>check=1</c> to only check it): 200 <see cref="ServerRename"/>, 400 <c>invalid</c>, or 409 with the reason in <c>status</c> (<c>same</c>, <c>taken</c>, <c>cooldown</c> with <c>until</c>, <c>hunt</c>, <c>banned</c>, <c>claim</c>), or 429 past 60 checks or renames an hour.</summary>
    public const string Rename = "/account/rename";
    /// <summary>POST with <c>X-Requested-With</c>: 200 <see cref="ServerDiscordInvite"/>, <c>First</c> true only the first time for the account.</summary>
    public const string Discord = "/account/discord";
    /// <summary>GET with the cookie: 200 <see cref="Resurgence.Services.Referral"/>, the player's referral code, recruits and tiers (camelCase JSON); 401 <c>signed_out</c> without a session.</summary>
    public const string Referral = "/account/referral";
    /// <summary>POST with <c>X-Requested-With</c> and the JSON <c>{"code": "..."}</c>: 200 <see cref="ReferralEntered"/> (<c>status: ok</c>), or 409 <c>{"status": reason}</c> with the reason <c>unknown</c>, <c>own</c>, <c>already</c>, <c>expired</c>, <c>banned</c> or <c>closed</c>; 429 <c>rate_limited</c> with <c>Retry-After</c>.</summary>
    public const string ReferralCode = "/account/referral/code";
    /// <summary>GET with the cookie: 200 <see cref="Resurgence.Services.DailyLinks"/>, the operator's links with their rewards and whether each was claimed today (camelCase JSON; no links when none is set); 401 <c>signed_out</c> without a session.</summary>
    public const string DailyLinks = "/account/daily-links";
    /// <summary>POST with <c>X-Requested-With</c> and the JSON <c>{"key": "..."}</c>: pays the link's reward once per link and UTC day and answers 200 <c>{"url"}</c> either way; 404 <c>unknown</c> for a key that is not set.</summary>
    public const string DailyLinksClaim = "/account/daily-links/claim";
    /// <summary>POST with <c>X-Requested-With</c>: 200 <see cref="ServerRestoreOffer"/>, <c>First</c> true only the first time for the account, and never for one that restored a backup zip or has an upload (an archive claim does not count).</summary>
    public const string RestoreOffer = "/account/restore-offer";
    /// <summary>GET with the cookie: 200 <see cref="ServerEventPanel"/> for a player who plays the running event, else <c>{"event": null}</c> (no <c>Name</c>).</summary>
    public const string EventPanel = "/account/events/panel";
    /// <summary>GET with the cookie: 200 <see cref="ServerDonate"/>, the Donate page's settings and the player's time played; 401 <c>signed_out</c> without a session.</summary>
    public const string Donate = "/account/donate";
    /// <summary>GET with the cookie: 200 <see cref="ServerInventory"/>, the player's own items, one row per owned copy.</summary>
    public const string Inventory = "/account/inventory";
    /// <summary>GET with the cookie: 200 <see cref="LodgeList"/>; PUT with <c>X-Requested-With</c> and the JSON <c>{name, locked}</c> to <c>/&lt;id&gt;/settings</c> (the lodge's style stays): 200 <c>{ok}</c>, 404 for a lodge that is not theirs, 400 for a bad name.</summary>
    public const string Lodges = "/account/lodges";
    /// <summary>GET with the cookie: 200 <see cref="FeederList"/>; POST with <c>X-Requested-With</c> and the JSON <c>{currency: pack|em|gm, max_amount, buy_bait?, max_bait_price?}</c> to <c>/&lt;id&gt;/refill</c>: 200 <see cref="RefillReply"/>, 404 for an unknown feeder, 400 for a bad body.</summary>
    public const string Feeders = "/account/feeders";
    /// <summary>GET with the cookie: 200 <see cref="ServerBundleOffers"/>, what each bundle the store lists costs the player now (the list price less the share of the items already owned up to their limit).</summary>
    public const string Bundles = "/account/bundles";
    /// <summary>GET with the cookie: 200 <see cref="ServerPlaced"/>, the player's own placed tents, callers, blinds, stands, tripods, towers, climbing ropes, bait sites and decoys.</summary>
    public const string Placed = "/account/placed";
    public const long MaxZipBytes = 1L << 30;
    /// <summary>POST with <c>X-Requested-With</c> and <c>?name=</c> (the file's name): the body is one trophy shot the game saved on the player's PC, at most <see cref="ShotMaxBytes"/>; <c>{status, message}</c>, status
    /// <c>review</c> (kept for an operator, shown on the kill only once approved), <c>has_picture</c>, <c>already</c>, <c>invalid</c>, <c>full</c>, <c>limit</c>, <c>busy</c>, <c>paused</c> (the server's disk is nearly full) or <c>too_large</c>.</summary>
    public const string Shots = "/account/shots";
    public const int ShotMaxBytes = 6 << 20;
    /// <summary>One request's body at most, under a proxy's 100 MB.</summary>
    public const int PartBytes = 90 << 20;

    /// <summary>The reader's language, as the server takes it (<c>de</c>, <c>pt-BR</c>); empty without a culture.</summary>
    public static string Language => System.Globalization.CultureInfo.CurrentUICulture.Name;

    /// <summary>The path of a page whose texts the server translates (the mission pages <see cref="Missions"/>, <see cref="DailyMissions"/>, <see cref="EventPanel"/>; the competitions <see cref="ServerCompetitionsApi.List"/> and <see cref="ServerCompetitionsApi.One"/> and a hunter's trophies; the change markers of <see cref="ServerSessionApi.HuntingDays"/>; the item names, variants and descriptions of
    /// <see cref="Inventory"/>, <see cref="ServerCatalogApi.Store"/> and <see cref="ServerCatalogApi.Item"/>) with <c>?lang=</c> the reader's <see cref="Language"/>, as the news feed gets it (the server falls back to English
    /// where it has no text); the path as it is without a culture. A path with a query gets <c>&amp;lang=</c>.</summary>
    public static string InLanguage(string path) => Language is { Length: > 0 } language ? $"{path}{(path.Contains('?') ? '&' : '?')}lang={Uri.EscapeDataString(language)}" : path;
}

/// <summary>A conversation of <see cref="ServerAccountApi.Messages"/>: <c>Ts</c> is unix seconds, <c>Profile</c> whether the partner has a profile to link to (the server's notices have none; a server that does not say has one), <c>Blocked</c> whether the player blocked the partner, <c>Key</c> what the other calls take for it (the handle, but <c>@notice</c> for the server's notices: a player may have the notice sender's name); a server that does not say has the handle.</summary>
public sealed record ServerConversation(string Handle, string Preview, long Ts, bool Unread, string? Avatar = null, bool Profile = true, bool Blocked = false, string? Key = null);

public sealed record ServerConversations(ServerConversation[] Conversations);

/// <summary>A message of <see cref="ServerAccountApi.MessagesThread"/>: <c>Mine</c> when the player wrote it; <c>Id</c> is there for one a player sent the player (the one it can report).</summary>
public sealed record ServerMessage(bool Mine, string Content, long Ts, long Id = 0);

public sealed record ServerThread(ServerMessage[] Messages);

/// <summary>The event of <see cref="ServerAccountApi.Events"/> that runs now: its <c>Name</c>, the game's reserve numbers it covers (empty: every reserve) and the start hours it offers there (<c>start_hours</c>, null for none).</summary>
public sealed record ServerEvent(string Name, string Define, int[] Reserves, [property: System.Text.Json.Serialization.JsonPropertyName("start_hours")] int[]? StartHours = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("drawn_reserves")] int[]? Drawn = null);

/// <summary><see cref="ServerAccountApi.Addons"/>: the offered add-ons, in the server's order.</summary>
public sealed record ServerAddons(Addon[] Addons);

/// <summary><see cref="ServerAccountApi.Events"/>: <c>Event</c> is null when none runs; <c>Locked</c>: every player plays the event and the setting cannot be changed (an older server sends none: false).</summary>
public sealed record ServerEvents(bool Play, bool Locked, ServerEvent? Event);

/// <summary><see cref="ServerAccountApi.Discord"/>: <c>First</c> is true the first time the account is asked.</summary>
public sealed record ServerDiscordInvite(bool First);

/// <summary><see cref="ServerAccountApi.Donate"/>: <c>MinHours</c> is the server's <c>donate_min_hours</c>, <c>Seconds</c> the player's playtime on this server only (the statistics' <c>huntSecondsHere</c>), the rest each way's setting (null: unset).</summary>
public sealed record ServerDonate(int MinHours, long Seconds, string? Btc, string? Eth, string? Sol, string? Ltc, string? Kofi);

/// <summary><see cref="ServerAccountApi.RestoreOffer"/>: <c>First</c> is true the first time the account is asked and it has neither restored a backup zip nor an upload.</summary>
public sealed record ServerRestoreOffer(bool First);

public sealed record ServerEventObjective(string Title, bool Done);

/// <summary>A reward of an event mission, one per distinct reward: <c>Kind</c> is gm, em, item or trophy; <c>Amount</c> is set for gm and em (the sum of their lines), <c>ItemId</c> for an item; <c>Slot</c> is the picture slot of an item or a trophy, null for none; <c>Name</c> already carries the count of a reward listed several times ("6× First Aid Kit").</summary>
public sealed record MissionReward(string Kind, int? Amount, [property: System.Text.Json.Serialization.JsonPropertyName("item_id")] int? ItemId, string Name, string? Slot);

public sealed record ServerEventMission(int Id, string Title, string State, ServerEventObjective[] Objectives, MissionReward[] Rewards, string? Desc = null);

public sealed record ServerEventItem(int Id, string Name);

/// <summary>A level of the community bar: <c>Min</c> hogs of the community reach it, <c>Em</c> is its em$, <c>Trophy</c> the picture slot of its lantern.</summary>
public sealed record CampaignTier(int Level, int Min, int Em, string Trophy, bool Reached);

public sealed record CampaignRow(int Rank, string Handle, string? Avatar, int Count);

/// <summary>The top of the board and the player's own <c>Rank</c> (null: not ranked).</summary>
public sealed record CampaignBoard(int? Rank, CampaignRow[] Rows);

/// <summary>The hog campaign of an event: <c>Qualify</c> hogs make a hunter qualify, <c>Own</c> are the player's, <c>Community</c> all hunters'.</summary>
public sealed record EventCampaign(int Qualify, int Own, bool Qualified, int Community, CampaignTier[] Tiers, CampaignBoard Leaderboard, DateTimeOffset Ends);

public sealed record PresentItem(int Id, string Name);

/// <summary>What a present of one colour pays: <c>Gm</c> gm$ and <c>Em</c> em$ (0: none).</summary>
public sealed record PresentType(string Colour, int Gm, int Em);

/// <summary>A gift of the community: <c>Min</c> presents found by all hunters open it, <c>Reached</c> says they have, <c>Given</c> that the player has had it.</summary>
public sealed record PresentTier(int Level, int Min, bool Reached, bool Given, PresentItem[] Items);

/// <summary>The presents of an event: <c>Qualify</c> presents of the player's own share him in the community's gifts, <c>Own</c> are his, <c>Community</c> all hunters'; every pickup counts. <c>Reserves</c> are the reserves the presents lie on (empty: every reserve; null: the server does not say).</summary>
public sealed record EventPresents(int Qualify, int Own, bool Qualified, int Community, PresentType[] Types, PresentTier[] Tiers, int[]? Reserves = null);

/// <summary>How rare an event animal is: about 1 in <c>OneIn</c> of <c>Of</c> (a word the window has a text for: <c>female_reindeer</c>, <c>red_fox</c>, <c>lynx</c>, <c>moose</c>, <c>roe_buck</c>).</summary>
public sealed record EventRarity([property: System.Text.Json.Serialization.JsonPropertyName("one_in")] int OneIn, string Of);

/// <summary>A card of the event's animals block: <c>Key</c> names its picture slot (<c>event-christmas-animal-&lt;key&gt;</c>) and its name, <c>Reserves</c> are the game's reserve numbers (null or empty: every reserve), <c>Rarity</c> is null for an animal that is not rare.</summary>
public sealed record EventAnimal(string Key, int Species, int? Coat, int[]? Reserves, EventRarity? Rarity, EventCoat[]? Coats = null);

/// <summary>A coat of an event animal and the share of that animal's kind that has it, in percent (<c>Key</c> names its text, <c>Events.Coat.&lt;key&gt;</c>).</summary>
public sealed record EventCoat(string Key, double Percent);

/// <summary><see cref="ServerAccountApi.EventPanel"/>: <c>Start</c> and <c>End</c> are unix seconds; <c>Name</c> is null when there is no panel; <c>Banner</c> and <c>Background</c> are picture slot names; <c>Campaign</c>, <c>Presents</c> and <c>Animals</c> are null for an event without one.</summary>
public sealed record ServerEventPanel(string? Name, string? Title, long Start, long End, ServerEventMission[]? Missions, ServerEventItem[]? Items, EventCampaign? Campaign = null, string? Banner = null, string? Background = null,
    EventPresents? Presents = null, ServerEventCompetition[]? Competitions = null, EventAnimal[]? Animals = null, EventDaily? Daily = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("ended_competitions")] ServerEventCompetition[]? EndedCompetitions = null);
/// <summary>An item of <see cref="ServerAccountApi.Inventory"/>: <c>Guid</c> names the copy; <c>Units</c> is null for an item that is not counted; <c>Category</c> and <c>CategoryName</c> are the store's sub-category, "" for none; <c>Slot</c> is above 0 when <c>Equipped</c>; <c>Expires</c> is unix seconds, 0 for an unlimited license, null for none;
/// <c>Sell</c> is what selling the copy back pays now, null when it cannot be sold. <c>KindCategory</c> and <c>KindCategoryName</c> are the sub-category of an event item's kind; absent for any other item, and from an older server.</summary>
public sealed record ServerInventoryItem(int Id, string Name, string Variant, string Category, string CategoryName, int? Units, int Slot, bool Equipped, long? Expires = null, long Guid = 0, ServerSellOffer? Sell = null,
    string? KindCategory = null, string? KindCategoryName = null);

/// <summary>What selling a copy back pays: <c>Currency</c> is <c>em</c> or <c>gm</c>.</summary>
public sealed record ServerSellOffer(string Currency, long Refund);

public sealed record ServerInventory(ServerInventoryItem[] Items, bool Hunting = false);

/// <summary>An item of <see cref="ServerAccountApi.Placed"/>: <c>Id</c> is its guid (what <see cref="ServerLaunchApi.Launch"/> takes as <c>tent</c>), <c>Reserve</c> the web's reserve number,
/// <c>Kind</c> tent, caller, groundblind, waterfowlblind, treestand, tripod, deployabletower, climbing, decoy, bait, feeder, tripodrest, target, shootingmat or flag, <c>X</c> and <c>Y</c> percent of the reserve's map picture like a <see cref="ServerStart"/>,
/// <c>Variant</c> which one of its kind it is (<see cref="MapMarker.Variants"/>), <c>Left</c> the seconds until the variant ends (a tower being built or taken down).</summary>
public sealed record ServerPlacedItem(long Id, int Reserve, string Kind, string Name, double X, double Y, string? Variant = null, long? Left = null);

public sealed record ServerPlaced(ServerPlacedItem[] Items);

/// <summary>A saved loadout of <see cref="ServerAccountApi.Loadouts"/>; its <c>Id</c> is what <see cref="ServerLaunchApi.Launch"/> takes as <c>loadout</c>.</summary>
public sealed record ServerLoadout(int Id, string Name);

/// <summary>A mission of <see cref="ServerAccountApi.Missions"/>: <c>State</c> is active, available, completed or locked; <c>Reserve</c>, <c>Species</c> and <c>Weapon</c> are "" for none;
/// <c>ObjectiveCounts</c> how far each open counted objective of an active mission is, one entry per objective, null for the others (absent without one, and from an earlier server: none shown),
/// <c>ObjectivesDone</c> holds one flag per objective (absent from an earlier server: none done), <c>ObjectiveWeapons</c> one list per objective of the weapons it accepts, one name per weapon (empty for an objective that names none; absent from an earlier server: none shown),
/// <c>Solo</c> the mission counts in solo hunts only (absent for the others and from an earlier server),
/// <c>Placed</c> the reserves where an animal of an open objective of an active mission appears when a hunt starts (absent from an earlier server: none shown).</summary>
public sealed record ServerMission(int Id, string Title, string Desc, string State, string[] Objectives, string Reward, string Reserve, string Species, string Weapon, string[]? Needs = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("objectives_done")] bool[]? ObjectivesDone = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("objective_weapons")] string[][]? ObjectiveWeapons = null,
    string[]? Placed = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("objective_counts")] ObjectiveCount?[]? ObjectiveCounts = null,
    bool Solo = false);

/// <summary>A pack of <see cref="ServerAccountApi.Missions"/>: <c>Missions</c> are mission ids in display order.</summary>
public sealed record ServerMissionGroup(int Id, string Title, string Desc, bool Favourite, int[] Missions);

/// <summary>A day of the daily calendar: its number (the streak day: 8 to 14 for the second block), the difficulty id (1 easy, 2 medium, 3 hard) as <c>Stars</c>, its reward in gm$ and whether it
/// was a day the streak's protection carried over: missed, unpaid and not counted.</summary>
public sealed record ServerDailyDay(int Number, int Stars, int Gms, bool Protected = false);

/// <summary>The mission of a day of <see cref="ServerDaily"/>: empty (no <c>Title</c>) for a day that has none; <c>Done</c> once every objective is finished; <c>Species</c> the species define (null when the mission names none), <c>Gender</c> 0 male or 1 female, <c>Giver</c> the giver's alias in lower case (null when it has none).</summary>
public sealed record ServerDailyMission(string Title, string Desc, string[] Objectives, string Reserve, string[] Rewards, bool Done, string? Species = null, int Gender = 0, string? Giver = null,
                                       [property: System.Text.Json.Serialization.JsonPropertyName("objectives_done")] bool[]? ObjectivesDone = null,
                                       [property: System.Text.Json.Serialization.JsonPropertyName("objective_counts")] ObjectiveCount?[]? ObjectiveCounts = null);

/// <summary>The Resume Streak card the daily missions page offers: its store item <c>Id</c>, <c>Name</c> and how many the player <c>Owned</c>.</summary>
public sealed record ServerResume(int Id, string Name, int Owned);

/// <summary>The daily missions page: <c>Today</c> is the number of today's day, <c>EndsIn</c> the seconds until the day ends;
/// <c>Missions</c> are in the order of <c>Days</c>; <c>Resume</c> the Resume Streak card (null when the server's catalogue has none);
/// <c>ProtectionFrom</c> the date (yyyy-MM-dd) the streak's protection is ready again, null while it is ready; <c>ResumeUntil</c> the last date (yyyy-MM-dd) a broken streak can be resumed, null without one; <c>StreakLonger</c> that the running streak is already longer than the broken one (false from a server that does not send it).</summary>
public sealed record ServerDaily(int Today, [property: System.Text.Json.Serialization.JsonPropertyName("ends_in")] int EndsIn, ServerDailyDay[] Days, ServerDailyMission[] Missions, ServerResume? Resume = null,
                                 [property: System.Text.Json.Serialization.JsonPropertyName("protection_from")] string? ProtectionFrom = null,
                                 [property: System.Text.Json.Serialization.JsonPropertyName("resume_until")] string? ResumeUntil = null,
                                 [property: System.Text.Json.Serialization.JsonPropertyName("streak_longer")] bool StreakLonger = false);

public sealed record ServerMissions(ServerMission[] Missions, ServerMissionGroup[] Groups, int Completed,
    [property: System.Text.Json.Serialization.JsonPropertyName("auto_mission_activate")] bool Auto,
    [property: System.Text.Json.Serialization.JsonPropertyName("activate_only_favourite")] bool OnlyFavourite,
    [property: System.Text.Json.Serialization.JsonPropertyName("hide_completed_favourite")] bool HideCompletedFavourite);

/// <summary><see cref="ServerAccountApi.AvatarChoices"/>: <c>Current</c> the player's avatar URL (null for none), <c>Ids</c> the game's avatars the player can choose, <c>Locked</c> the store's avatars it has not unlocked, <c>Imported</c> the link of the picture imported from the player's backup (null without one),
/// <c>Ingame</c> the link of the picture the player took in game (null without one) and <c>IngameTs</c> the time it was taken (Unix seconds),
/// <c>Face</c> the id of the head the game draws the player with (the listed avatar of that id; null for none) and <c>Own</c> true while the current picture is the imported or the in-game one.</summary>
public sealed record ServerAvatars(string? Current, long[]? Ids, ServerLockedAvatar[]? Locked, string? Imported, long? Face = null, bool Own = false, string? Ingame = null, [property: System.Text.Json.Serialization.JsonPropertyName("ingame_ts")] long? IngameTs = null);

/// <summary>A store avatar the player cannot choose yet: its id, the store <c>Item</c> that unlocks it and its name.</summary>
public sealed record ServerLockedAvatar(long Id, long? Item, string? Name);

/// <summary>A ban of <see cref="ServerAccountApi.Bans"/>: the banned player's <c>Handle</c>, <c>Avatar</c> link (null for none) and <c>Ts</c> unix seconds.</summary>
public sealed record ServerGameBan(string Handle, string? Avatar, long Ts);

public sealed record ServerGameBans(ServerGameBan[] Bans);

/// <summary>A cookie session of <see cref="ServerAccountApi.Devices"/>: <c>Id</c>, <c>Kind</c> (<c>web</c>, <c>app</c>, <c>link</c> or empty), the browser or launcher <c>Label</c>, the browser's <c>Lang</c>, <c>First</c> and <c>Last</c> use in unix seconds and whether it is the <c>Current</c> one.</summary>
public sealed record ServerDevice(string Id, string? Kind, string? Label, string? Lang, long First, long Last, bool Current, bool Launcher = false);

public sealed record ServerDevices(ServerDevice[] Devices);

/// <summary><see cref="ServerAccountApi.HeaderChoices"/>: <c>Current</c> the file name the player chose (null for the default header), <c>Pictures</c> the unlocked ones.</summary>
public sealed record ServerHeaders(string? Current, ServerHeaderPicture[]? Pictures);

/// <summary>A header picture of <see cref="ServerHeaders"/>: its <c>File</c> name (<c>exploration_3.png</c>) and the <c>Title</c> of its achievement category.</summary>
public sealed record ServerHeaderPicture(string File, string Title);

/// <summary>The state of <see cref="ServerAccountApi.Rename"/>: the <c>handle</c>, the <c>cooldownDays</c>, <c>nextAt</c> unix seconds (null: now), <c>blocked</c> and <c>formerly</c>.</summary>
public sealed record ServerNameChange(string Handle, int CooldownDays, long? NextAt, string? Blocked, string? Formerly);

/// <summary>An answer of <see cref="ServerAccountApi.Rename"/>: <c>status</c>, <c>until</c> unix seconds of a cooldown, <c>applied</c> and <c>nextAt</c> unix seconds.</summary>
public sealed record ServerRename(string Status, long? Until = null, bool Applied = false, long? NextAt = null);

/// <summary>The JSON of <see cref="ServerAccountApi.Archive"/> with <c>?name=</c>, and of <see cref="ServerSessionApi.FindOld"/> (the same shape): what a claim of the old profile would restore.</summary>
public sealed record ArchiveFindJson(bool Found, string? Handle, long Hunterscore, int Items, int Trophies, int Lodges, bool Skills, bool Statistics, bool Achievements, bool NameFree)
{
    public ArchiveFind ToFind() => Found ? new("found", new(Handle ?? "", Hunterscore, Items, Trophies, Lodges, Skills, Statistics, Achievements, NameFree)) : new("notfound");
}
