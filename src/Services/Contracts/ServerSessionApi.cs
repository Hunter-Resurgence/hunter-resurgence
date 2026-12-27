namespace Resurgence.Services;

/// <summary>What the community server serves on the website's own host (docs/website.md#sign-in): the cookie and its paths. Sign-in is a browser navigation to <see cref="SteamLogin"/>.</summary>
public static class ServerSessionApi
{
    public const string Cookie = "hr_session";
    /// <summary>The cookie of a sign-in in progress (Path=/, 15 minutes); the pages of <see cref="Pending"/>'s steps read it.</summary>
    public const string LoginCookie = "hr_login";
    /// <summary>GET with the login cookie and <c>X-Requested-With: XMLHttpRequest</c>: 200 <see cref="SignInStep"/>, or 404 when no sign-in is in progress. The steps' forms post to <c>/auth/handle</c> and <c>/auth/confirm</c> themselves, with the step's token.</summary>
    public const string Pending = "/auth/pending";
    /// <summary>POST with the login cookie, <c>X-Requested-With</c> and the form <c>csrf</c> (the steps token) and <c>old</c>: 200 <see cref="ArchiveFindJson"/> (the profile the name pages Find looks for), or 404 when no sign-in waits for its name or the server has no archive.</summary>
    public const string FindOld = "/auth/handle/find";
    /// <summary>GET with the cookie: 200 <see cref="ServerAccount"/>, or 401 when signed out.</summary>
    public const string Me = "/auth/me";
    /// <summary>POST with the cookie and <c>X-Requested-With: XMLHttpRequest</c>: 204, the session is deleted.</summary>
    public const string SignOut = "/auth/signout";
    /// <summary>Takes <c>?next=</c>, a local path to come back to.</summary>
    public const string SteamLogin = "/auth/steam/login";
    /// <summary>GET <c>?page=n</c>: 200 <see cref="ServerBoard"/>; GET <c>/hunters/&lt;handle&gt;</c>: 200 <see cref="ServerProfile"/> or 404; GET <c>/hunters/&lt;handle&gt;/statistics</c>: 200 <see cref="Totals"/> or 404.
    /// Every <c>/hunters/</c> route needs the cookie: 401 <c>signed_out</c> without a session.</summary>
    public const string Hunters = "/hunters";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/skills</c>: 200 <see cref="ServerSkills"/> or 404. With the cookie.</summary>
    public const string SkillsSuffix = "/skills";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/dogs</c>: 200 <see cref="ServerDogs"/> or 404. With the cookie.</summary>
    public const string DogsSuffix = "/dogs";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/achievements</c>: 200 <see cref="ServerAchievements"/> or 404. With the cookie.</summary>
    public const string AchievementsSuffix = "/achievements";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/challenges</c>: 200 <see cref="ServerChallenges"/> or 404. With the cookie.</summary>
    public const string ChallengesSuffix = "/challenges";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/trophies?page=n</c>: 200 <see cref="ServerTrophies"/> or 404. With the cookie.</summary>
    public const string TrophiesSuffix = "/trophies";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/ranks</c>: 200 <see cref="ServerRanks"/> or 404. With the cookie.</summary>
    public const string RanksSuffix = "/ranks";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/friends?page=n</c>: 200 <see cref="ServerFriendsPage"/> or 404. With the cookie.</summary>
    public const string FriendsSuffix = "/friends";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/best</c>: 200 <see cref="ServerBest"/> or 404. With the cookie.</summary>
    public const string BestSuffix = "/best";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/hunts?page=n</c>: 200 <see cref="ServerHunts"/> or 404; GET <c>/hunters/&lt;handle&gt;/hunts/&lt;id|latest&gt;</c>: 200 <see cref="ServerHunt"/> or 404. With the cookie.</summary>
    public const string HuntsSuffix = "/hunts";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/score/&lt;kill&gt;</c>: 200 <see cref="ServerSheet"/> or 404. With the cookie.</summary>
    public const string ScoreSuffix = "/score";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/antler/&lt;id&gt;</c>: 200 <see cref="ServerAntler"/> (the short sheet of a shed antler of a hunt) or 404. With the cookie.</summary>
    public const string AntlerSuffix = "/antler";
    /// <summary>GET <c>/hunters/&lt;handle&gt;/gallery?page=n</c>: 200 <see cref="ServerGalleryPage"/> or 404. With the cookie.</summary>
    public const string GallerySuffix = "/gallery";
    /// <summary>With the cookie (401 when signed out), every route: GET <c>/leaderboards/&lt;lanebandit|bustthrough&gt;?page=n</c>: 200 <see cref="ServerGameBoard"/>.
    /// Under it, the species boards by season (<c>season</c> missing: the current one; 0: all time):
    /// <c>/seasons</c> 200 <see cref="ServerSeasons"/>; <c>/&lt;score|range&gt;</c> 200 <see cref="ServerSpeciesBoards"/>; <c>/&lt;score|range&gt;/&lt;species&gt;?page=n</c> 200 <see cref="ServerRowsPage"/>;
    /// <c>/&lt;score|range&gt;/&lt;species&gt;/me</c> 200 <see cref="ServerRow"/> or 404 when not ranked; <c>/halloffame</c> 200 <see cref="ServerHall"/>, none for all time and the current season.</summary>
    public const string Leaderboards = "/leaderboards";
    /// <summary>GET with the cookie (401 when signed out): 200 <see cref="HuntingStats"/>, the server-wide hunting statistics.</summary>
    public const string HuntingStatistics = "/stats/hunting";
    /// <summary>GET with the cookie (401 when signed out), optional <c>?from=&lt;date&gt;&amp;to=&lt;date&gt;&amp;reserve=&lt;id&gt;&amp;species=&lt;id&gt;</c>: 200 <see cref="HuntingDaily"/>; 404 from an older server.</summary>
    public const string HuntingDays = HuntingStatistics + "/daily";
    /// <summary>GET with the cookie: 200 <see cref="HuntingNow"/>; 404 from an older server.</summary>
    public const string HuntingLastWeek = HuntingStatistics + "/now";
    /// <summary>GET with the cookie: 200 <see cref="HuntingMore"/>; 404 from an older server.</summary>
    public const string HuntingMoreViews = HuntingStatistics + "/more";
}

/// <summary>The JSON of <see cref="ServerSessionApi.Me"/>: <c>ems</c> and <c>gms</c> are the wallet, <c>imperial</c> whether the player chose imperial units, <c>timeZone</c> the time zone the player chose for the pages' times (empty: the browser's), <c>dateFormat</c> how the pages write a date and <c>timeFormat</c> a time (null from an older server: the default), <c>discordLinked</c> whether the hunter linked a Discord account,
/// <c>discordVeteranAt</c> the HunterScore of the "Veteran" role (both null when the server has Linked Roles off), <c>steamLicence</c> whether the player's Steam account owns the game: owned, not_owned or unknown (null from an older server).</summary>
public sealed record ServerAccount(long UserId, string Handle, int Hunterscore = 0, int Rank = 0, int Ems = 0, int Gms = 0, string? Avatar = null, bool Imperial = false, bool? DiscordLinked = null, int? DiscordVeteranAt = null, string? SteamLicence = null, string? TimeZone = null, string? DateFormat = null, string? TimeFormat = null);

/// <summary>A hunter on the hunterscore board of <see cref="ServerSessionApi.Hunters"/>.</summary>
public sealed record ServerHunter(int Rank, string Handle, int Hunterscore, string? Avatar = null);

/// <summary>A hunter's profile header of <see cref="ServerSessionApi.Hunters"/>: <c>membership</c> is its title ("" without one), <c>avatar</c> the URL of its picture,
/// <c>background</c> the file name of the header picture the player chose, <c>ribbon</c> that of the collector ribbon (null without one).</summary>
public sealed record ServerProfile(string Handle, int Hunterscore, int Rank, string? Membership, string? Avatar, string? Background = null, string? Ribbon = null);

/// <summary>One page of the top 100 of the hunterscore board of <see cref="ServerSessionApi.Hunters"/>; <c>Around</c> the player's own place and the 50 above and below it that are past the top 100.</summary>
public sealed record ServerBoard(int Page, int Pages, ServerHunter[] Rows, ServerHunter[]? Around = null);

/// <summary>A hunter's best score on a minigame board of <see cref="ServerSessionApi.Leaderboards"/>.</summary>
public sealed record ServerGameRow(int Rank, string Handle, long Value, string? Avatar = null);

/// <summary>One page of the top 100 of a minigame board of <see cref="ServerSessionApi.Leaderboards"/>; <c>Around</c> as on <see cref="ServerBoard"/>.</summary>
public sealed record ServerGameBoard(int Page, int Pages, ServerGameRow[] Rows, ServerGameRow[]? Around = null);

/// <summary>A season of <see cref="ServerSeasons"/>: its times are Unix seconds; <c>End</c> is null for the current season, and <c>Start</c> for a season the server gives no start.</summary>
public sealed record ServerSeason(int No, long? Start, long? End);

/// <summary>The seasons of <see cref="ServerSessionApi.Leaderboards"/>; all time (0) is not listed.</summary>
public sealed record ServerSeasons(int Current, ServerSeason[] Seasons);

/// <summary>A place on a species board: <c>Value</c> is the score or the distance in metres, <c>WeaponName</c> the weapon's name ("" when unknown),
/// <c>Ts</c> the kill's Unix seconds, <c>Kill</c> the id of its sheet (0 for none).</summary>
public sealed record ServerRow(int Rank, string Handle, double Value, string? WeaponName, long Ts, long Kill, string? Avatar = null);

/// <summary>A species and its best three places of the overview of a species board.</summary>
public sealed record ServerSpeciesBoard(int Species, string Name, ServerRow[] Top);

public sealed record ServerSpeciesBoards(ServerSpeciesBoard[] Boards);

/// <summary>A page of the top 100 of a species; <c>Around</c> as on <see cref="ServerBoard"/>.</summary>
public sealed record ServerRowsPage(int Page, int Pages, ServerRow[] Rows, ServerRow[]? Around = null);

/// <summary>The best score and the best range of a species in an ended season.</summary>
public sealed record ServerHallRow(int Id, string Species, ServerRow? Score, ServerRow? Range);

public sealed record ServerHall(ServerHallRow[] Rows);

/// <summary>A hunter's skills of <see cref="ServerSessionApi.SkillsSuffix"/>: every number is a level plus the fraction of its span (2.5: level 2, 50%).</summary>
public sealed record ServerSkills(ServerSpeciesSkill[] Species, ServerWeaponSkill[] Weapons);

public sealed record ServerSpeciesSkill(string Name, double Spotting, double? Tracking, string? Image = null);

public sealed record ServerWeaponSkill(string Name, string? Group, double Value, long? Id = null, string? Variation = null, string[]? Finishes = null);

/// <summary>One page of a hunter's trophies of <see cref="ServerSessionApi.TrophiesSuffix"/>.</summary>
public sealed record ServerTrophies(int Page, int Pages, int Total, ServerTrophy[] Rows);

/// <param name="Date">The day, yyyy-MM-dd; empty when the trophy has none.</param>
/// <param name="Image">The picture's file name without its extension (null without one).</param>
public sealed record ServerTrophy(string Name, string Date, long? CompetitionId = null, string? Competition = null, string? Image = null);

/// <summary>A hunter's dogs of <see cref="ServerSessionApi.DogsSuffix"/>: <c>Percent</c> is the way to the next level.</summary>
public sealed record ServerDogs(ServerDog[] Dogs);

public sealed record ServerDog(int Id, string Name, string Type, string? Variation, int Level, int Percent, ServerDogSkill[] Skills, int Ribbons);

public sealed record ServerDogSkill(string Skill, string Title, string Type, int Level);

/// <summary>A hunter's ranks and milestones of <see cref="ServerSessionApi.RanksSuffix"/>: <c>Cap</c> is the most a rank row adds to the hunterscore.</summary>
public sealed record ServerRanks(long Cap, ServerRank[] Ranks, ServerMilestone[] Milestones);

/// <param name="Category">animals, weapons or collectables.</param>
/// <param name="Value">The count of ethical kills or pickups, before the cap.</param>
public sealed record ServerRank(long Id, string Category, string Name, long Value);

/// <param name="Category">animals, weapons, exploration or day-mission.</param>
/// <param name="Steps">The thresholds; <c>Value</c> the counter they are reached by.</param>
public sealed record ServerMilestone(string Category, string Title, long[] Steps, long Value, string? Icon = null, string? StepTitle = null, string? StepText = null);

/// <summary>A hunter's achievements of <see cref="ServerSessionApi.AchievementsSuffix"/>: the progress of each category, how many are unlocked and the latest.</summary>
public sealed record ServerAchievements(ServerAchievementCategory[] Categories, int Unlocked, ServerAchievement[] Recent);

public sealed record ServerAchievementCategory(string Name, int Level, int Done, int Total);

/// <param name="Date">The day, yyyy-MM-dd.</param>
public sealed record ServerAchievement(string Title, string Description, string Date, string? Icon = null, int Value = 0);

/// <summary>The challenges of <see cref="ServerSessionApi.ChallengesSuffix"/>: every one of the server's list, with whether the hunter completed it.</summary>
public sealed record ServerChallenges(ServerChallenge[] Rows);

/// <param name="Done">Whether the hunter completed it.</param>
/// <param name="Date">The completion day, yyyy-MM-dd; null when not done or the row has none.</param>
public sealed record ServerChallenge(string Title, string Description, bool Done, string? Date = null);

/// <summary>One page of a hunter's friends of <see cref="ServerSessionApi.FriendsSuffix"/>.</summary>
public sealed record ServerFriendsPage(int Page, int Pages, int Total, ServerFriendRow[] Rows);

public sealed record ServerFriendRow(string Handle, int Hunterscore, string? Avatar = null);

/// <summary>A hunter's all-time personal bests of <see cref="ServerSessionApi.BestSuffix"/>, one row per species.</summary>
public sealed record ServerBest(ServerBestRow[] Rows);

/// <param name="Range">In metres.</param>
/// <param name="Ts">When the kill was made, Unix seconds.</param>
public sealed record ServerBestRow(string Species, double Score, double Range, string Weapon, long Ts, long Kill);
/// <summary>One page of a hunter's gallery of <see cref="ServerSessionApi.GallerySuffix"/>: <c>Label</c> is the score of the kill the photo shows ("" without one).</summary>
public sealed record ServerGalleryPage(int Page, int Pages, int Total, ServerPhoto[] Rows);

/// <param name="Kill">The kill the photo shows when <c>/hunters/&lt;handle&gt;/score/&lt;kill&gt;</c> answers; null otherwise.</param>
/// <param name="Share">On the player's own rows: the bare link of the picture, for the Share window; null otherwise.</param>
/// <param name="Hunter">On a trophy shot the player took of another member's kill in a multiplayer hunt: that member's handle (the photo and <c>Kill</c> are his); null otherwise.</param>
/// <param name="Imported">True on a picture an operator put in the gallery with no kill: <c>Label</c> is then empty (the number in its file's name is not a score), <c>Reserve</c> and <c>Date</c> (local, <c>yyyy-MM-dd HH:mm</c>; the server places the picture at that date read as UTC) are what the name said.</param>
/// <summary>A row of <see cref="ServerGalleryPage"/>. <c>Taken</c> (Unix seconds, UTC), <c>X</c> and <c>Y</c> (map position) are left out when unknown or hidden from the reader; <c>DetailsShared</c> is on the reader's own rows only.</summary>
public sealed record ServerPhoto(long Id, string Animal, string Label, string Url, string Thumbnail, long? Kill = null, string? Share = null, string? Hunter = null, bool Imported = false, string? Reserve = null, string? Date = null, string? CardShare = null, long? Taken = null, double? X = null, double? Y = null, bool? DetailsShared = null);

/// <summary>A player of <see cref="ServerAccountApi.Friends"/>: <c>Online</c> while a hunt of theirs is open; <c>Avatar</c> the URL of their picture (null for none).</summary>
public sealed record ServerPlayer(string Handle, bool Online, string? Avatar = null);

/// <summary>The signed-in player's friends of <see cref="ServerAccountApi.Friends"/>: <c>Requests</c> asked them to be friends, <c>Pending</c> were asked by them.</summary>
public sealed record ServerFriends(ServerPlayer[] Friends, ServerPlayer[] Requests, ServerPlayer[] Pending);

/// <summary>The players of <see cref="ServerAccountApi.FriendSearch"/>.</summary>
public sealed record ServerPlayers(ServerPlayer[] Hunters);

/// <summary>A row of <see cref="ServerAccountApi.Wallet"/>: <c>Created</c> is Unix seconds, <c>Amount</c> never negative (the balances show the direction).</summary>
public sealed record ServerWalletRow(long Created, double Amount, double PreBalance, double PostBalance, string? Summary, ServerWalletItem[]? Items, int Qty);

public sealed record ServerWalletItem(string? Name);

/// <summary>The totals of <see cref="ServerAccountApi.Wallet"/>/spent: em$ and gm$ paid.</summary>
public sealed record ServerSpent(double Spent, [property: System.Text.Json.Serialization.JsonPropertyName("silver_spent")] double SilverSpent);

/// <summary>One page of a hunter's hunt history of <see cref="ServerSessionApi.HuntsSuffix"/>: <c>Start</c> is Unix seconds, <c>Lodge</c> the name of the hunt's start ("" without one, at a tent or at a place the catalogue
/// does not list: <c>LodgeUnknown</c> is true then).</summary>
public sealed record ServerHunts(int Page, int Pages, int Total, ServerHuntRow[] Rows);

public sealed record ServerHuntRow(long Id, long Start, long Seconds, string Reserve, string Lodge, int Collectables, int Kills, bool LodgeUnknown = false);

/// <summary>One hunt of <see cref="ServerSessionApi.HuntsSuffix"/>: <c>Start</c> and <c>End</c> are Unix seconds (<c>End</c> null while it is open); the weapons and species rows are the statistics tab's;
/// the achievements have no <c>Date</c>: they were earned when the hunt ended.</summary>
public sealed record ServerHunt(long Id, string Reserve, string Lodge, long Start, long? End, WeaponStat[] Weapons, SpeciesStat[] Animals, double DistanceKm, long Seconds, ServerKill[] Kills,
    ServerPickup[]? Collectables = null, ServerAntler[]? Antlers = null, ServerAchievement[]? Achievements = null, bool LodgeUnknown = false, CollectableStat[]? CollectableTypes = null, long? HarvestGm = null);

/// <param name="Ts">Unix seconds.</param>
public sealed record ServerPickup(string Name, double Score, long Ts);

/// <summary>A shed antler of a hunt; <c>Define</c> names its picture, <c>Ts</c> is Unix seconds (0: not known; an older server sends neither), <c>Id</c> opens its sheet (0: it has none; an older server sends none).
/// <c>ExpeditionId</c> is the hunt it was found in, sent with the sheet only.</summary>
public sealed record ServerAntler(string Species, bool Double, double Score, string Define = "", long Ts = 0, long Id = 0, long ExpeditionId = 0);

/// <param name="When">The harvest time, Unix seconds.</param>
/// <param name="Sheet">Whether the kill has a score sheet to open.</param>
/// <param name="Taxidermy">Only on the signed-in player's own harvests that can be taxidermized or already were.</param>
/// <param name="Shots">The number of hits; <c>WeaponsUsed</c> the distinct weapons of the hits (an older server sends neither).</param>
public sealed record ServerKill(long Id, string Species, string Weapon, string Ammo, double DistanceM, double Score, double WeightKg, long When, bool Sheet, ServerTaxidermy? Taxidermy = null,
    double? HarvestValue = null, int? Shots = null, string[]? WeaponsUsed = null, string Define = "", string Gender = "", string Texture = "common", string ScoreType = "",
    int? SpeciesId = null, int[]? Organs = null, bool Carcass = false);

/// <summary>The taxidermy of a harvest of <see cref="ServerKill"/>: <c>End</c> is the harvest plus 72 hours (ISO, UTC), <c>Done</c> is taxidermy or skull once bought.</summary>
public sealed record ServerTaxidermy(DateTime End, int Ems, int Gms, bool Skull, string? Done);

/// <summary>The 200 reply of <see cref="ServerAccountApi.Harvests"/>: what was bought and the wallet after it.</summary>
public sealed record ServerTaxidermized(string Done, int Ems, int Gms);

/// <summary>A kill's score sheet of <see cref="ServerSessionApi.ScoreSuffix"/>, <see cref="ScoreSheet"/> on the wire; <c>When</c> is Unix seconds.</summary>
public sealed record ServerSheet(string Kind, string Species, SheetFact[] Facts, SheetRow[] Rows, ServerAbnormal[] Abnormal, SheetFact[] Sums, string Weapon, bool Scope, string Ammo, double DistanceM,
    string State, string BodyPart, string Stance, string Platform, double WeightKg, string Type, double WoundTime, int Integrity, string ShotLocation, int Shots, long When, long ExpeditionId, double Score, double HarvestValue, string? Gender = null, int? Reserve = null, SheetHit[]? Hits = null, string? Photo = null,
    SheetShot[]? ShotRows = null, SheetSponsor[]? Sponsors = null, bool? Ethical = null, bool? HasScore = null, double? IntegrityExact = null, string? Texture = null, ServerAbnormal[]? Crown = null, ServerWorked? Worked = null, bool Carcass = false);

/// <summary>The worked sheet of a species whose sheet an older launcher did not have (the elk, the non-typical racks, the moose, the bison): <see cref="ServerSheet.Worked"/> holds it, and the sheet's own <c>kind</c> stays "antler" with no rows, which that launcher draws as before.</summary>
public sealed record ServerWorked(string Kind, SheetFact[] Facts, SheetRow[] Rows, ServerAbnormal[] Abnormal, SheetFact[] Sums, ServerAbnormal[]? Crown = null);

public sealed record ServerAbnormal(double Right, double Left);
