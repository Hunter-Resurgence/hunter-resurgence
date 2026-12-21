namespace Resurgence.Services;

public sealed record Account(string Avatar);
/// <summary>An avatar picture of the settings; a locked one is unlocked by buying the store item <c>Item</c>. <c>InGame</c>: while the player's own picture is selected, the listed avatar whose head the game draws the player with.
/// <c>FromGame</c>: the player's own picture taken in game (the other own picture is the one imported from a backup), <c>Taken</c> the UTC time it was taken. <c>Preview</c>: what the page draws instead of <c>Id</c> (which stays the choice's key) when the link would not load in the page: the picture's bytes as a <c>data:</c> address.</summary>
public sealed record AvatarChoice(string Id, string Name, bool Locked, long? Item = null, bool InGame = false, bool FromGame = false, DateTime? Taken = null, string? Preview = null);
/// <summary>A profile header picture the player has unlocked: its file name (what <see cref="IAccountService.SetHeaderPictureAsync"/> takes), the title of its achievement category and the picture slot the profile draws it in.</summary>
public sealed record HeaderPicture(string File, string Title)
{
    public string Slot => "profile-bg-" + Path.GetFileNameWithoutExtension(File);
}
/// <summary>The profile header picture the player chose (<c>Current</c>, null while the profile keeps its default one) and the ones they have unlocked.</summary>
public sealed record HeaderChoices(string? Current, IReadOnlyList<HeaderPicture> Pictures);

/// <summary>A line of the recruit rewards: an item with a store page, or plain text such as 50 Em$.</summary>
public sealed record RewardItem(string Text, int? ItemId);
public sealed record RewardRow(string Purchase, IReadOnlyList<RewardItem> YouGet, IReadOnlyList<RewardItem> OneTime);
public sealed record Recruit(string Handle, DateOnly Joined, string Reward);
/// <summary>The recruit page: the player's referral link, the reward table and the friends who joined.</summary>
public sealed record Recruiting(string Link, IReadOnlyList<RewardRow> Rewards, IReadOnlyList<Recruit> Recruits);
/// <summary>A player the signed-in player banned from their multiplayer games (the game's Ban button): the avatar slot or link (<see cref="Avatars.Slot"/>) and the day of the ban.</summary>
public sealed record GameBan(string Handle, DateTime When, string Avatar = Avatars.Default);

/// <summary>One sign-in of the signed-in player (Settings, "Signed-in devices"): <see cref="Id"/> names it to <see cref="IAccountService.RevokeDeviceAsync"/>; <see cref="Kind"/> is <c>web</c> (the website), <c>app</c> (the launcher or another app), <c>link</c> (the launcher's old start page)
/// or empty (a sign-in made before the list); <see cref="Label"/> the browser ("Firefox 133 · Windows") or the launcher's version, null while not known; <see cref="Lang"/> the browser's first language; <see cref="Current"/> the one this page signed in with;
/// <see cref="Launcher"/> the sign-in the launcher made (an <c>app</c> one that is not, is another app, like the backup tool).</summary>
public sealed record SignedInDevice(string Id, string Kind, string? Label, string? Lang, DateTime First, DateTime Last, bool Current, bool Launcher = false);

/// <summary>The rename control's state (Settings): <see cref="NextAt"/> is when the player's next own rename is possible (null: now, his first is free); <see cref="Blocked"/> why none is possible now (<c>hunt</c>: a hunt of his is open, <c>banned</c>
/// or <c>claim</c>: his archive claim waits for the operator; null: nothing blocks it); <see cref="Formerly"/> the handle he left less than <see cref="CooldownDays"/> days ago, still reserved for him (null: none).</summary>
public sealed record NameChange(string Handle, int CooldownDays, DateTimeOffset? NextAt, string? Blocked, string? Formerly);

/// <summary>The answer to a rename or to a check of a name: <see cref="Status"/> is <c>ok</c>, <c>invalid</c>, <c>same</c>, <c>taken</c> (also a name another player left lately), <c>cooldown</c> (<see cref="Until"/>: when it is possible), <c>hunt</c>, <c>banned</c>, <c>claim</c>, <c>rate_limited</c> (too many checks) or <c>error</c> (no answer);
/// <see cref="Applied"/>: the name was changed, not only checked; <see cref="NextAt"/> then the day the next rename is possible (null: no cooldown).</summary>
public sealed record RenameOutcome(string Status, DateTimeOffset? Until = null, bool Applied = false, DateTimeOffset? NextAt = null)
{
    public bool Ok => Status == "ok";
}

public interface IAccountService
{
    /// <summary>Raised when the avatar or the units change (the bar shows the avatar, the pages the units).</summary>
    event Action? Changed;
    Task<Account> AccountAsync();
    Task<IReadOnlyList<AvatarChoice>> AvatarsAsync();
    Task<Result> SetAvatarAsync(string id);
    /// <summary>The header pictures the player has unlocked and the one chosen; none without a session or when the server does not answer.</summary>
    Task<HeaderChoices> HeaderPicturesAsync();
    /// <summary>Chooses the profile header picture among the unlocked ones by its file name; empty goes back to the default one.</summary>
    Task<Result> SetHeaderPictureAsync(string file);
    /// <summary>Saves the player's units on the account (the game's and the pages'): imperial (yards, pounds) or metric; raises <see cref="Changed"/> so the pages read them again (<see cref="Session.Imperial"/>).</summary>
    Task<Result> SetImperialAsync(bool imperial);
    /// <summary>Saves the time zone the pages show times in (a tz database name; empty follows the browser's) on the account; raises <see cref="Changed"/> (<see cref="Session.TimeZone"/>).</summary>
    Task<Result> SetTimeZoneAsync(string zone);
    /// <summary>Saves how the pages write a date (one of <see cref="DisplayFormats.Dates"/>) on the account; raises <see cref="Changed"/> (<see cref="Session.DateFormat"/>).</summary>
    Task<Result> SetDateFormatAsync(string format);
    /// <summary>Saves how the pages write a time (one of <see cref="DisplayFormats.Times"/>) on the account; raises <see cref="Changed"/> (<see cref="Session.TimeFormat"/>).</summary>
    Task<Result> SetTimeFormatAsync(string format);
    /// <summary>The player's harvest card, the default one until they saved another (also without a session, or when the server does not answer).</summary>
    Task<HarvestCardSettings> HarvestCardAsync();
    /// <summary>Saves the player's harvest card on the account; null goes back to the default card.</summary>
    Task<Result> SetHarvestCardAsync(HarvestCardSettings? card);
    /// <summary>Whether the player's notable trophy shots are posted to the community's Discord channel (#2053); true until the player turns it off, null without a session or when the server does not answer.</summary>
    Task<bool?> TrophyFeedAsync();
    /// <summary>Turns the posting of the player's trophy shots to Discord on or off; it stops later posts and deletes none.</summary>
    Task<Result> SetTrophyFeedAsync(bool post);
    /// <summary>The state of the rename control; null without a session or when the server does not answer.</summary>
    Task<NameChange?> NameChangeAsync();
    /// <summary>Renames the signed-in player to <paramref name="handle"/> (the sign-up rule, free, not reserved, at most one in the cooldown, the first free), or with <paramref name="check"/> only says whether it could be done; raises <see cref="Changed"/> once renamed (the bar and the pages take the new handle).</summary>
    Task<RenameOutcome> RenameAsync(string handle, bool check);
    Task<Recruiting> RecruitingAsync();
    /// <summary>The players the signed-in player banned from their games, the latest first; none without a session or when the server does not answer.</summary>
    Task<IReadOnlyList<GameBan>> GameBansAsync();
    /// <summary>Lifts the signed-in player's ban of the player, who can join their games again.</summary>
    Task<Result> UnbanAsync(string handle);
    /// <summary>The player's signed-in devices (cookie sessions), the latest use first; empty without a session; null when the server does not answer (not "no sign-in": the page offers to try again).</summary>
    Task<IReadOnlyList<SignedInDevice>?> DevicesAsync();
    /// <summary>Ends the device's sign-in (the one the page itself signed in with signs it out).</summary>
    Task<Result> RevokeDeviceAsync(string id);
    /// <summary>Ends every sign-in of the player and every game token (a running game stops at its next request); the caller signs out locally after it (<see cref="ISessionService.SignOutAsync"/>).</summary>
    Task<Result> SignOutEverywhereAsync();
}
