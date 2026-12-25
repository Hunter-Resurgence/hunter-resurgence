namespace Resurgence.Services;

/// <summary>An add-on the server offers (an animal beyond the original game's) and whether the player has it on.</summary>
/// <param name="Id">The server's id, <c>wolverine</c> or <c>mandarin_duck</c>.</param>
public sealed record Addon(string Id, bool On);

/// <summary>The signed-in player's add-on switches (<see cref="ServerAccountApi.Addons"/>). A change counts from the next start of the game.</summary>
public interface IAddonsService
{
    /// <summary>The add-ons the server offers, in its order; null when it offers none, is older (404), did not answer, or the player is signed out. Never throws.</summary>
    Task<IReadOnlyList<Addon>?> GetAsync();

    /// <summary>Stores one switch; false when the server did not store it. Never throws.</summary>
    Task<bool> SetAsync(string id, bool on);
}
