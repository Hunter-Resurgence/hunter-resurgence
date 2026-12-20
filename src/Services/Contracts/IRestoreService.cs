namespace Resurgence.Services;

/// <param name="Status">What became of an upload: <c>restored</c>, <c>review</c> (kept for the operator, nothing restored), <c>already</c>, <c>taken</c>, <c>invalid</c>, <c>busy</c>, <c>quota</c> (the account stores as many zips for the operator as allowed), <c>paused</c> (the server takes no uploads for now), <c>too_large</c>, <c>signed_out</c>, or <c>unavailable</c> (no community server). The page shows a localised headline for it.</param>
/// <param name="Message">The server's own plain words (English), shown under the headline.</param>
/// <param name="Report">The technical report of a restore (what was read, stored and dropped), or null.</param>
public sealed record RestoreResult(string Status, string Message, string? Report = null);

/// <param name="Ts">Unix seconds the zip was kept.</param>
/// <param name="Note">Where it stands, in the server's English: "waiting for the operator", or the reason the operator's approve was refused.</param>
/// <param name="Format"><c>ours</c> (our backup tool's zip) or <c>other</c> (another tool's), by the reader that parsed it.</param>
public sealed record KeptZip(long Ts, string Note, string Format = "ours");

/// <param name="Ts">Unix seconds of the decision.</param>
/// <param name="Kind"><c>restored</c> or <c>rejected</c>.</param>
/// <param name="UserId">The backup's user id.</param>
/// <param name="Handle">Restored: the account's name now.</param>
/// <param name="HandleKept">Restored: the account kept its own name (the backup's was not adopted).</param>
/// <param name="Reason">Rejected: the operator's reason in their words, possibly empty.</param>
public sealed record RestoreDecision(long Ts, string Kind, long? UserId, string? Handle, bool HandleKept, string Reason);

/// <param name="RestoredUserId">The backup's user id this account restored (once), or null.</param>
/// <param name="Review">The zips kept for the operator, oldest first.</param>
/// <param name="Decisions">What the operator decided about the others, oldest first.</param>
/// <param name="Room">The account can store one more zip (false at its limits).</param>
public sealed record RestoreStatus(long? RestoredUserId, IReadOnlyList<KeptZip> Review, IReadOnlyList<RestoreDecision> Decisions, bool Room = true);

/// <param name="State"><c>waiting</c>, <c>restored</c> or <c>rejected</c>.</param>
/// <param name="Ts">Unix seconds of the claim.</param>
public sealed record ArchiveClaim(string State, string Handle, long Ts);

/// <param name="Enabled">False: the server keeps no old profiles, the page hides the claim box.</param>
/// <param name="Claimed">The account's own claim, or null.</param>
public sealed record ArchiveStatus(bool Enabled, ArchiveClaim? Claimed);

/// <summary>An old public profile the server kept: what a claim would restore.</summary>
public sealed record ArchivedProfile(string Handle, long Hunterscore, int Items, int Trophies, int Lodges, bool Skills, bool Statistics, bool Achievements, bool NameFree);

/// <param name="Status"><c>found</c>, <c>notfound</c>, <c>limit</c> (too many searches today) or <c>unavailable</c>.</param>
public sealed record ArchiveFind(string Status, ArchivedProfile? Profile = null);

/// <summary>The player's own backup and data on the community server (docs/server/restore.md#upload-a-backup-zip).</summary>
public interface IRestoreService
{
    /// <summary>Null: signed out, or the server did not answer.</summary>
    Task<RestoreStatus?> StatusAsync();

    /// <summary>Send the backup zip. Never throws for a refusal or a network failure: the result says. <paramref name="progress"/> gets the bytes of the zip sent so far.</summary>
    Task<RestoreResult> UploadAsync(Stream zip, long length, IProgress<long>? progress = null);

    /// <summary>Send one trophy shot the game saved on the player's PC (<see cref="ServerAccountApi.Shots"/>); <paramref name="name"/> is the file's name. Never throws for a refusal or a network failure: the result's status says
    /// (<c>review</c>: kept for an operator, shown only once approved; <c>has_picture</c>, <c>already</c>, <c>invalid</c>, <c>full</c>, <c>limit</c>, <c>busy</c>, <c>paused</c>, <c>too_large</c>, <c>signed_out</c> or <c>unavailable</c>).</summary>
    Task<RestoreResult> UploadShotAsync(string name, Stream picture, long length);

    /// <summary>Delete the account and all its data. True when the server did.</summary>
    Task<bool> DeleteAsync();

    /// <summary>Whether the claim box shows, and the account's own claim. Null: signed out, or the server did not answer.</summary>
    Task<ArchiveStatus?> ArchiveStatusAsync();

    /// <summary>Look an old hunter name up (5 a day).</summary>
    Task<ArchiveFind> FindArchivedAsync(string name);

    /// <summary>Claim the old profile. The result's status: <c>restored</c>, <c>review</c>, <c>refused</c>, <c>unknown</c>, <c>limit</c>, <c>confirm</c>, <c>signed_out</c> or <c>unavailable</c>.</summary>
    Task<RestoreResult> ClaimArchivedAsync(string oldName, bool useOldName);
}

/// <summary>A trophy shot found on the player's PC: its file name (the server reads the time, the reserve and the animal from it), its size, and a way to read it.</summary>
public sealed record LocalShotFile(string Name, long Length, Func<Stream> Open);

/// <summary>The trophy shots the game saved on this PC, where the program can look (the launcher: the Pictures folder); a website has none, and the player picks the files.</summary>
public interface ILocalShots
{
    /// <summary>The files that look like a game's trophy shot (its name), up to the size the server takes; empty when there is none.</summary>
    IReadOnlyList<LocalShotFile> Find();
}
