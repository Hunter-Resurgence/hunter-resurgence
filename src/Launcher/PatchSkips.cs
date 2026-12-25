using Microsoft.Extensions.Logging;

namespace Resurgence.Launcher;

/// <summary><c>skip_patches</c> of launcher.json (docs/launcher.md#skip_patches): the names a player wrote, as hr_core's ids.</summary>
static class PatchSkips
{
    /// <summary>The ids of the patches to leave out, from the launcher.json at <paramref name="prefsPath"/> as it is now. A name is a patch's id (<c>log_lock</c>) or what launcher.log calls it (<c>log lock</c>, with or without <c>patch</c>);
    /// any other name is logged and ignored, and so is the host patch, without which the game would not reach the community server.</summary>
    public static string[] Read(string prefsPath, ILogger? log)
    {
        var ids = new List<string>();
        foreach (var name in Prefs.Load(prefsPath).SkipPatches)
        {
            var wanted = Key(name);
            if (HrCore.PatchNames.FirstOrDefault(p => Key(p.Key) == wanted || Key(p.Value) == wanted).Key is { } id) { if (!ids.Contains(id)) ids.Add(id); }
            else if (wanted == "host") log?.LogWarning("skip_patches: the host patch cannot be skipped, ignored");
            else log?.LogWarning("skip_patches: {Name} is not a patch name, ignored", name);
        }
        return [.. ids];
    }

    static string Key(string name)
    {
        var key = name.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        return key.EndsWith("_patch", StringComparison.Ordinal) ? key[..^"_patch".Length] : key;
    }
}
