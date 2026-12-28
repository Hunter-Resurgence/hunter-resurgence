namespace Resurgence.Services;

/// <summary>The profile header; <see cref="Own"/> is the signed-in player, <see cref="Friend"/> a friend of theirs, <see cref="RequestPending"/> a friend request of the signed-in player that is not answered yet.
/// <see cref="Tabs"/> are the tabs the page shows (null: all of them, the mock's); <see cref="Avatar"/> is the slot of the player's picture (null: the default one);
/// <see cref="Background"/> is the header picture the player chose on the live site, without its extension (null: none); <see cref="Ribbon"/> is the collector ribbon (moose, elk, bear, fox or turkey, by the share of
/// the achievement thresholds earned) the header hangs under the avatar on every tab, without its extension (null: none).</summary>
public sealed record Profile(string Handle, int HunterScore, int Rank, string Membership, bool Online, bool Own, bool Friend, bool RequestPending = false,
    IReadOnlySet<string>? Tabs = null, string? Avatar = null, string? Background = null, string? Ribbon = null);
/// <summary>A progress bar of the ranks tab: <see cref="Level"/> is the rank reached, or on the live site the whole count (past the cap too), <see cref="Done"/> of <see cref="Total"/> the way to the next one;
/// <see cref="Id"/> is the rank's game id, which names its picture (0: none, the mock's).</summary>
public sealed record RankBar(string Name, long Level, int Done, int Total, long Id = 0);
/// <param name="Icon">The picture path without extension, which names the slot <c>ach-icon-&lt;icon&gt;</c> (null: none); <paramref name="Value"/> the threshold reached (0: not known).</param>
public sealed record Achievement(string Title, string Description, DateOnly Date, string? Icon = null, int Value = 0);
/// <summary>The "Your progress" widget: score out of the next goal, rank and the newest achievement (null when none).</summary>
public sealed record Progress(int Score, int Max, int Rank, Achievement? Latest);

/// <param name="Date">The completion day (null: none is shown).</param>
/// <param name="Done">False: not completed yet, shown greyed out.</param>
public sealed record Challenge(string Title, string Description, DateOnly? Date = null, bool Done = true);
public sealed record AchievementSummary(IReadOnlyList<RankBar> Categories, int Unlocked, IReadOnlyList<Achievement> Recent);
/// <summary>A row of milestones: <see cref="Steps"/> are the goals, <see cref="Value"/> the player's count, <see cref="Done"/> of the steps reached;
/// <see cref="Icon"/> the achievement's picture path without extension (the live site), null on the mock; <see cref="StepTitle"/> and <see cref="StepText"/> the
/// catalogue's texts of a step, "%d" standing for its threshold.</summary>
public sealed record Milestone(string Title, int Done, IReadOnlyList<int> Steps, int Value, string? Icon = null, string StepTitle = "", string StepText = "")
{
    /// <summary>Step <paramref name="i"/>'s progress: a reached step is full; the next one counts from the step before it (1424 h of 8760 after 720 is 704 of 8040);
    /// a later one counts from 0 (<see cref="Value"/> of its threshold). <c>Percent</c> is rounded, at most 99 for a step not reached.</summary>
    public (bool Reached, int Have, int Need, int Percent) Progress(int i)
    {
        if (i < Done) return (true, Steps[i], Steps[i], 100);
        var prev = i == Done && i > 0 ? Steps[i - 1] : 0;
        var (have, need) = (Math.Max(Value - prev, 0), Steps[i] - prev);
        return (false, have, need, Math.Min((int)Math.Round(100.0 * have / Math.Max(need, 1), MidpointRounding.AwayFromZero), 99));
    }
}
/// <summary>A round gauge: Spotting, Tracking or Shooting, its level and the percent to the next level.</summary>
public sealed record SkillRing(string Label, int Level, int Percent);
/// <summary>A skill card; weapon skills have a <see cref="Group"/> (the weapon category) and are one per weapon type, named by its base weapon, with the type's other <see cref="Finishes"/> (null or empty for a weapon alone).</summary>
public sealed record Skill(string Name, string? Group, IReadOnlyList<SkillRing> Rings, string? Image = null, long? Id = null, string? Variation = null, IReadOnlyList<string>? Finishes = null);

/// <param name="Longest">The longest shot in metres, null when nothing was hit.</param>
public sealed record WeaponStat(string Weapon, string Ammo, int Shots, double Accuracy, int Kills, double KillsPerHit, double? Longest, long? WeaponId = null, long? AmmoId = null);
public sealed record SpeciesStat(string Name, int Spotted, int Tracked, int Harvested);
/// <param name="Category">The catalogue's category of the type in lower case (`mushroom`, `skull`...), "" when not known; the hunt page writes the scores by it.</param>
public sealed record CollectableStat(string Name, int Collected, double Total, double Max, string Category = "");
/// <param name="DistanceKm">The total: restored plus this server's.</param>
/// <param name="HuntSeconds">The total: restored plus this server's.</param>
/// <param name="DistanceKmHere">The distance of this server's hunts only; null when the server does not send it (an older one), then only the total shows.</param>
/// <param name="HuntSecondsHere">The time of this server's hunts only; null as <paramref name="DistanceKmHere"/>.</param>
public sealed record Totals(IReadOnlyList<WeaponStat> Weapons, IReadOnlyList<SpeciesStat> Animals, IReadOnlyList<CollectableStat> Collectables, double DistanceKm, int HuntSeconds,
    double? DistanceKmHere = null, int? HuntSecondsHere = null);
/// <summary>A confirmed kill of an expedition; <see cref="Id"/> opens its score sheet.</summary>
/// <summary>The taxidermy of the player's own harvest: until when it can be bought (<see cref="End"/>, UTC), the price in em$ or in gm$, whether the species has a skull to mount, and what was
/// bought already (<see cref="Done"/>: <c>taxidermy</c> or <c>skull</c>, null while nothing was).</summary>
public sealed record TaxidermyOffer(DateTime End, int Ems, int Gms, bool Skull = false, string? Done = null);
/// <summary>A taxidermy that went through: what was bought and the wallet after it.</summary>
public sealed record TaxidermyDone(string Done, int Ems, int Gms);
/// <param name="Sheet">Whether the kill has a score sheet to open (a restored kill has none yet).</param>
/// <param name="HarvestValue">Null: not known (an older server does not send it); so for <paramref name="Shots"/> and <paramref name="WeaponsUsed"/>, the distinct weapons of the hits.</param>
/// <param name="Define">The species' define in lower case, which names the animal's picture with <paramref name="Gender"/> (male or female, "" from an older server or for a restored kill that saved none: then no letter in the head and no picture) and <paramref name="Texture"/> (the coat, common for the usual one); "" without a define.
/// <paramref name="ScoreType"/> is the letter the score carries ("" for none). <c>Carcass</c>: a picked-up carcass, which counts for nothing (#2175).
/// <paramref name="SpeciesId"/> and <paramref name="Organs"/> name the card's X-ray: the outline of the species (with <paramref name="Gender"/>) and one red picture per organ id any hit crossed; the id is null for a kill without a species, and both are from an older server, which draws none (it answers 0 both for no species and for species 0: only the latter has a <c>Define</c>).</param>
public sealed record Kill(long Id, string Species, string Weapon, string Ammo, double DistanceM, double Score, double WeightKg, DateTime When, TaxidermyOffer? Taxidermy = null, bool Sheet = true,
    double? HarvestValue = null, int? Shots = null, IReadOnlyList<string>? WeaponsUsed = null, string Define = "", string Gender = "", string Texture = "common", string ScoreType = "",
    int? SpeciesId = null, IReadOnlyList<int>? Organs = null, bool Carcass = false);
/// <summary>A collectable picked up during an expedition.</summary>
public sealed record Pickup(string Name, double Score, DateTime When);
/// <summary>A shed antler picked up during an expedition: <c>Double</c> for a pair, else a single one.</summary>
/// <param name="Define">The name of the antler's picture, the species' define in lower case ("" without one); <paramref name="When"/> when it was picked up (null: not known).</param>
/// <param name="Id">What opens the antler's sheet (<see cref="IProfileService.SheetAsync"/>, kind antler); 0: it has none.</param>
public sealed record ShedAntler(string Species, bool Double, double Score, string Define = "", DateTime? When = null, long Id = 0);
/// <param name="End">Null while the expedition is not over.</param>
/// <param name="CollectableTypes">One row per collectable type of the hunt (collected, total and best score), null from an older server.</param>
/// <param name="Achievements">The thresholds earned when it ended; <c>Date</c> is the day it ended.</param>
public sealed record Expedition(long Id, string Reserve, string Lodge, DateTime Start, DateTime? End, IReadOnlyList<WeaponStat> Weapons, IReadOnlyList<SpeciesStat> Animals,
    IReadOnlyList<Pickup> Collectables, IReadOnlyList<Achievement> Achievements, double DistanceKm, int Seconds, IReadOnlyList<ShedAntler> Antlers, IReadOnlyList<Kill> Kills, bool LodgeUnknown = false, IReadOnlyList<CollectableStat>? CollectableTypes = null, long? HarvestGm = null);
/// <param name="LodgeUnknown">The hunt started at a place the server's catalogue does not list (<paramref name="Lodge"/> is "" then).</param>
public sealed record HistoryRow(long Id, DateTime Start, int Seconds, string Reserve, string Lodge, int Collectables, int Kills, bool LodgeUnknown = false);
/// <param name="Kill">The kill sheet the row links to.</param>
public sealed record BestRow(string Species, double Score, double Range, string Weapon, DateTime When, long Kill);
/// <param name="Status">disabled, queued, building, empty (no expeditions) or done</param>
public sealed record PersonalBest(string Status, IReadOnlyList<BestRow> Rows);

/// <param name="Url">The address of the picture, for the share window.</param>
/// <param name="Thumbnail">The address of the picture the gallery grid shows, scaled to the tile (the server sends the full picture's address); without one the picture is the old interface's slot <c>photo-&lt;id&gt;</c>.</param>
/// <param name="Kill">The id of the kill the photo shows when the profile has its score sheet page (<c>/profile/&lt;handle&gt;/score/&lt;kill&gt;</c>); null otherwise.</param>
/// <param name="Share">The link the Share window hands out (the owner's own photos: the bare link, which anyone who has it opens, signed out too); null: <see cref="Url"/>.</param>
/// <param name="CardShare">The link of the picture with the owner's harvest card drawn on it, in the viewer's language (the owner's own photos that show a kill only); null: the Share window offers <see cref="Share"/> alone.</param>
/// <param name="Hunter">The handle of the hunter whose kill the photo shows when it is not the profile's own (a trophy shot of another member's kill in a multiplayer hunt): the photo is his, <see cref="Kill"/> is on his profile.</param>
/// <param name="Imported">Set on a picture an operator put in the gallery with no kill (an imported trophy shot): it has no kill sheet and no score (<see cref="Photo.Score"/> is 0: the number in its file's name is not a trophy score); <see cref="ImportedPhoto"/> is what the name said of the reserve and the date.</param>
/// <param name="Taken">When the picture was taken (UTC); null when unknown, or hidden from this reader.</param>
/// <param name="X">The map position (<see cref="Y"/> with it): the hunter's at the harvest; null when unknown or hidden.</param>
/// <param name="Y">See <see cref="X"/>.</param>
/// <param name="DetailsShared">On the reader's own pictures only: whether others see <see cref="Taken"/>, <see cref="X"/> and <see cref="Y"/>.</param>
public sealed record Photo(long Id, string Animal, double Score, string Url, string? Thumbnail = null, long? Kill = null, string? Share = null, string? Hunter = null, ImportedPhoto? Imported = null, string? CardShare = null,
    DateTime? Taken = null, double? X = null, double? Y = null, bool? DetailsShared = null);
/// <summary>What the file name of an imported picture says besides the animal: the reserve and the PC's local date and minute (<c>yyyy-MM-dd HH:mm</c>, no time zone), shown as text; the gallery places the picture at that date read as UTC.</summary>
public sealed record ImportedPhoto(string Reserve, string Date);
/// <param name="CompetitionId">Set when the trophy was won in a competition.</param>
/// <param name="Image">The picture's file name without its extension, which names the slot <c>trophy-&lt;image&gt;</c> (null: the mock's, by <see cref="Name"/>).</param>
public sealed record Trophy(string Name, DateOnly Date, long? CompetitionId, string? Competition, string? Image = null);
/// <summary>A breed skill of a dog: <see cref="Skill"/> is its define without the prefix (<c>LOYALTY_STAMINA</c>, which names the picture), <see cref="Title"/> shows when the pointer rests on it.</summary>
public sealed record DogSkill(string Skill, string Title, string Type, int Level);
/// <param name="Id">The dog item's id, which names its picture.</param>
/// <param name="Type">The dog item's name, <see cref="Variation"/> its variation.</param>
/// <param name="Percent">Experience on the way to the next level.</param>
/// <param name="Ribbons">The ribbon trophies reached.</param>
public sealed record Dog(int Id, string Name, string Type, string? Variation, int Level, int Percent, IReadOnlyList<DogSkill> Skills, int Ribbons);
public sealed record ProfileFriend(string Handle, int HunterScore, string Avatar = Avatars.Default);

/// <summary>A line of a scoring sheet; the three values sit in the columns of the sheet kind (null stays empty). <see cref="Key"/> is the label's key (<c>Sheet.&lt;key&gt;</c> in the resx files; <c>key:n</c> for a label with a number in it),
/// <see cref="No"/> the row's number of a tines sheet ("1.2"), <see cref="Location"/> where on the horn a bison sheet's circumference was taken (inches from the base); a server that sends no key leaves <see cref="Label"/>, the English text, to show.</summary>
public sealed record SheetRow(string Label, double? A, double? B, double? C, string? Key = null, string? No = null, double? Location = null);
/// <summary>A fact or sum of a scoring sheet with its <see cref="Key"/> as for <see cref="SheetRow"/>.</summary>
public sealed record SheetFact(string Label, double Value, string? Key = null);
/// <summary>One hit of a kill on the map picture of its reserve (<see cref="N"/> its number among all the kill's hits): the shooter's place and the animal's, as percent of the picture (never world coordinates).</summary>
public sealed record SheetHit(int N, double X, double Y, double AnimalX, double AnimalY);
/// <summary>One row of the shots table: hit <see cref="N"/> of the kill (<see cref="Scope"/> the scope's name, empty without one; the distance in metres, 0 when the hit has none). The labels (<see cref="State"/>, <see cref="BodyPart"/>, <see cref="Stance"/>, <see cref="Platform"/>)
/// are English; their keys (<see cref="StateKey"/>, <see cref="PartKeys"/> and <see cref="OrganKeys"/> the body parts and the organs hit, <see cref="StanceKey"/>, <see cref="PlatformKey"/>) are what the website translates, the English text staying where the server sent none.</summary>
public sealed record SheetShot(int N, string Weapon, string Scope, string Ammo, double DistanceM, string State, string BodyPart, string Stance, string Platform,
    string? StateKey = null, IReadOnlyList<string>? PartKeys = null, IReadOnlyList<string>? OrganKeys = null, string? StanceKey = null, string? PlatformKey = null);
/// <summary>The sponsor of a weapon or ammunition used for a hit: the store item and the name of its picture (<c>nosler_logo.jpg</c>), which says the cell of the sponsors sprite.</summary>
public sealed record SheetSponsor(long Item, string Name, string Image);
/// <summary>
/// The scoring sheet of a kill. <see cref="Kind"/> is "score" (the deer and elk sheet: Facts, Abnormal points, an elk's <see cref="Crown"/> points, Rows in right, left and difference columns, Sums), "moose" (the same, its one abnormal pair the numbers of
/// abnormal points), "horn" (the bison's: Facts the spreads that are not added, Rows in right, left and difference columns, Sums), "sheep" (the same, no locations, a Total row), "reindeer" (the same on antlers: three spreads, a spread credit in Sums), "skull" and "weight" (Rows with one value, in C),
/// "tusks" (Rows of weight, left and right tusk in the three columns, Sums with the factor of each column), "cic" (the ibex's and the goat's: Rows with a measurement in A, a pair's total in B and the points in C, a row with none a heading) or "antler" (Rows in left, right and points columns), "shed" (a shed antler's short sheet: <see cref="Species"/>, <see cref="Double"/> for a pair, <see cref="Score"/>, <see cref="When"/> and the hunt it was found in, <see cref="ExpeditionId"/>; <see cref="Define"/> names its picture; no rows: its tines were not measured). <see cref="Hits"/> are drawn on the map of <see cref="Reserve"/> (none: no map); <see cref="Photo"/> is the kill's trophy shot (the viewer's link; null: none).
/// <see cref="ShotRows"/> is one row of the shots table per hit, <see cref="Sponsors"/> the sponsors of the weapons and ammunition used; <see cref="Ethical"/> false and <see cref="HasScore"/> false (a kill with no score) print "Disqualified" and "N/A" for the score;
/// <see cref="IntegrityExact"/> is the trophy integrity as stored (<see cref="Integrity"/> is rounded; null from a server that does not send it); <see cref="Texture"/> is the animal's texture name (<see cref="Type"/> has it in English; "" from a server that does not send it).
/// </summary>
public sealed record ScoreSheet(string Kind, string Species, IReadOnlyList<SheetFact> Facts, IReadOnlyList<SheetRow> Rows, IReadOnlyList<(double Right, double Left)> Abnormal,
    IReadOnlyList<SheetFact> Sums, string Weapon, bool Scope, string Ammo, double DistanceM, string State, string BodyPart, string Stance, string Platform,
    double WeightKg, string Type, double WoundTime, int Integrity, string ShotLocation, int Shots, DateTime When, long ExpeditionId, double Score, double? HarvestValue, string Gender = "", int? Reserve = null, IReadOnlyList<SheetHit>? Hits = null, string? Photo = null,
    IReadOnlyList<SheetShot>? ShotRows = null, IReadOnlyList<SheetSponsor>? Sponsors = null, bool Ethical = true, bool HasScore = true, double? IntegrityExact = null, string Texture = "", IReadOnlyList<(double Right, double Left)>? Crown = null, string Define = "", bool Double = false, bool Carcass = false);

public interface IProfileService
{
    /// <summary>The server refused this client's reads (429): the pages say "wait a minute" instead of "not found", and nothing is asked until the pause is over (<see cref="ReadPauseHandler"/>).</summary>
    bool ReadsPaused => false;
    Task<Profile?> ProfileAsync(string handle);
    /// <param name="kind">overview (the Hunter Score bar first, then the categories), animals, weapons or collectables</param>
    Task<IReadOnlyList<RankBar>> RanksAsync(string handle, string kind);
    Task<AchievementSummary> AchievementSummaryAsync(string handle);
    /// <param name="kind">animals, weapons, exploration or day-mission</param>
    Task<IReadOnlyList<Milestone>> MilestonesAsync(string handle, string kind);
    Task<IReadOnlyList<Challenge>> ChallengesAsync(string handle);
    /// <param name="kind">species or weapons</param>
    Task<IReadOnlyList<Skill>> SkillsAsync(string handle, string kind);
    Task<Totals> TotalsAsync(string handle);
    /// <param name="kind">score (a kill's sheet: the server decides its kind) or antler (the short sheet of a shed antler, its <paramref name="id"/> that of <see cref="ShedAntler.Id"/>)</param>
    Task<ScoreSheet?> SheetAsync(string handle, string kind, long id);
    /// <summary>Whether others see the time and map position of the player's own gallery pictures (#2573); off until switched on.</summary>
    Task<Result> SetPhotoDetailsAsync(bool shared);
    /// <summary>The gallery, 24 photos a page.</summary>
    Task<Page<Photo>> GalleryAsync(string handle, int page);
    /// <summary>Deletes a picture of the player's own gallery.</summary>
    Task<Result> DeleteGalleryImageAsync(long id);
    /// <summary>The whole gallery as one zip file: a stream that may still be arriving, read it as it comes and dispose it.</summary>
    Task<Result<Stream>> GalleryZipAsync(string handle);
    /// <summary>The trophies, 24 a page.</summary>
    Task<Page<Trophy>> TrophiesAsync(string handle, int page);
    Task<IReadOnlyList<Dog>> DogsAsync(string handle);
    /// <summary>The friends of a hunter, 20 a page.</summary>
    Task<Page<ProfileFriend>> FriendsAsync(string handle, int page);
    /// <param name="id">Null for the latest expedition.</param>
    Task<Expedition?> ExpeditionAsync(string handle, long? id);
    /// <summary>The expedition list, 40 a page.</summary>
    Task<Page<HistoryRow>> HistoryAsync(string handle, int page);
    /// <param name="season">0 for all time</param>
    Task<PersonalBest> BestAsync(string handle, int season);
    /// <summary>Buys the taxidermy or the skull mount of the player's own harvest. The error is a Strings key (<c>Taxidermy.NotEnoughEms</c>, <c>NotEnoughGms</c>, <c>Already</c>, <c>TooLate</c>, <c>Failed</c>).</summary>
    /// <param name="product">taxidermy or skull</param>
    /// <param name="currency">ems or gms</param>
    Task<Result<TaxidermyDone>> TaxidermizeAsync(long killId, string product, string currency);
    Task<Progress> ProgressAsync();
    /// <summary>The launcher opens the single player map while this is 10 or less.</summary>
    Task<int> ExpeditionCountAsync();
}
