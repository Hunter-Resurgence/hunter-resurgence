namespace Resurgence.Services;

/// <summary>
/// One game start: the launch URL, and what the launcher hands <c>hr_core</c> in the launch block besides it: the server's per-launch <paramref name="Seed"/> (16 bytes), its <paramref name="LaunchId"/>
/// and the <paramref name="Payload"/> blob, fetched and checked against the SHA-256 the server named. All null when the server serves no payload (every fork, docs/hr-core.md).
/// A bare URL converts to a start without them.
/// </summary>
public sealed record GameLaunch(string Url, byte[]? Seed = null, string? LaunchId = null, byte[]? Payload = null)
{
    public static implicit operator GameLaunch(string url) => new(url);
}
