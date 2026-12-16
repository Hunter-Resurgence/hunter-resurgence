namespace Resurgence.Services;

/// <summary>
/// One game start: the launch URL, and what the launcher hands <c>hr_core</c> in the launch block besides it: the server's per-launch <paramref name="Seed"/> (16 bytes), its <paramref name="LaunchId"/>
/// and the <paramref name="Payload"/> blob, fetched and checked against the SHA-256 the server named. All null when the server serves no payload (every fork, docs/hr-core.md).
/// A bare URL converts to a start without them.
/// <paramref name="SpeciesReport"/>: called once, on the start's own thread, by a start whose game has a content folder to mount (hr_core's report has the content folder patch applied or not applied; it is off without one): with whether the content folder is mounted with the three species fixes applied, after hr_core's report and before the game runs its own code, so the server has the answer before the game's first connect. It blocks the start for as long as it runs: the caller bounds it.
/// </summary>
public sealed record GameLaunch(string Url, byte[]? Seed = null, string? LaunchId = null, byte[]? Payload = null, Action<bool>? SpeciesReport = null)
{
    public static implicit operator GameLaunch(string url) => new(url);
}
