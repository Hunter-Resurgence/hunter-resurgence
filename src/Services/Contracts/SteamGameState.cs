namespace Resurgence.Services;

/// <summary>What Steam's own files on this PC say about a game the launcher did not find (docs/launcher.md#install-with-steam). Unknown: nothing can be said.</summary>
public enum SteamGameState { Unknown, Downloading, Owned, NotOwned }
