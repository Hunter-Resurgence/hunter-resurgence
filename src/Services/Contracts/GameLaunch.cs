namespace Resurgence.Services;

/// <summary>
/// One game start: the launch URL, and what the launcher hands <c>hr_core</c> in the launch block besides it: the server's per-launch <paramref name="Seed"/> (16 bytes), its <paramref name="LaunchId"/>
/// and the <paramref name="Payload"/> blob, fetched and checked against the SHA-256 the server named. All null when the server serves no payload (every fork, docs/hr-core.md).
/// A bare URL converts to a start without them.
/// <paramref name="SpeciesReport"/>: called once, on the start's own thread, by a start whose report does not say the content folder patch is off for want of a folder (applied; refused or skipped count as not applied, and so does a report with no line for it, as when the closed part did not run): with whether the content folder is mounted with the three species fixes applied, after hr_core's report and before the game runs its own code, so the server has the answer before the game's first connect. It blocks the start for as long as it runs: the caller bounds it. It returns whether the game may run (<see cref="SpeciesVerdict"/>): anything but <see cref="SpeciesVerdict.Run"/> ends the game before it runs, as for a join of a host whose game has the content's species, which the server would refuse at its connect.
/// <paramref name="NoDayEnd"/>: the hunt starts in a seasonal event's evening hours (the server's <c>day_end: false</c>): hr_core moves the game's end of day past midnight (docs/hr-core.md).
/// <paramref name="ClockAhead"/>: this PC's clock minus the server's, as the answer to this start showed it (null: it had no <c>Date</c>): what the launcher goes by when its own check of the server got no answer.
/// <paramref name="PartMissing"/>: asked on the start's own thread, while the game waits to go on, when the optional part of the start did not run; false ends the game before it runs (the start is then refused). It may block for as long as the player takes.
/// </summary>
public sealed record GameLaunch(string Url, byte[]? Seed = null, string? LaunchId = null, byte[]? Payload = null, Func<bool, SpeciesVerdict>? SpeciesReport = null, bool NoDayEnd = false, TimeSpan? ClockAhead = null, Func<bool>? PartMissing = null)
{
    public static implicit operator GameLaunch(string url) => new(url);
}

/// <summary>What a species report decides for its game: it <see cref="Run"/>s, it is ended because the species fixes are not applied (<c>Launch.SpeciesFixes</c>), or because the server did not take the report (<c>Launch.SpeciesUnconfirmed</c>: no answer in time, signed out, an answer for this launch already held, an older server, a report the server refused).</summary>
public enum SpeciesVerdict { Run, FixesFailed, NotConfirmed }
