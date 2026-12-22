namespace Resurgence.Services;

/// <summary>The files directly in the game folder that a clean install does not have (#1253, docs/launcher.md#files-moved-out-of-the-game-folder). <paramref name="Extra"/>: <c>.dll</c> files not in the clean list and every <c>.asi</c> file (but none that is byte for byte the clean file of a changed or unreadable game DLL: its original renamed aside),
/// <c>d3d9.dll</c> first (a copy of the Windows file aborts the game as it creates its Direct3D device); "Move them aside" moves these. <paramref name="Changed"/>: game DLLs of another size or SHA-256 (an old <c>steam_api.dll</c>), never moved: only
/// Steam's verify puts them right.</summary>
public sealed record ModFiles(IReadOnlyList<string> Extra, IReadOnlyList<string> Changed)
{
    /// <summary>The extra files first (<c>d3d9.dll</c> leads them), then the changed ones, at most 5 named and "…" when there are more, as the install check lists them.</summary>
    public string Named => string.Join(", ", Extra.Concat(Changed).Take(5)) + (Extra.Count + Changed.Count > 5 ? ", …" : "");
}

/// <summary>One backup of files moved out of the game folder: when, the folder they are in now, their names.</summary>
public sealed record MovedFiles(DateTimeOffset At, string Folder, IReadOnlyList<string> Names);

/// <summary>The outcome of moving files out of the game folder or back. <paramref name="Error"/> is a text key with the file it names (<paramref name="File"/>, its <c>{0}</c>); <paramref name="Moved"/> the backup moved to or from.</summary>
public sealed record FileMove(bool Ok, string? Error = null, string? File = null, MovedFiles? Moved = null);
