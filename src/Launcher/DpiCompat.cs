using Microsoft.Win32;

namespace Resurgence.Launcher;

/// <summary>
/// Windows stretches a window of a program that does not declare DPI awareness (the game) when display scaling is above 100%, so a windowed picture is blurry and the pointer lands off. The per-user compatibility flag
/// <c>HIGHDPIAWARE</c> (Properties, Compatibility, "Override high DPI scaling behaviour: Application") turns that off for one exe. Written below HKCU: no admin, and it holds when Steam starts the game.
/// </summary>
static class DpiCompat
{
    const string Path = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    static readonly string[] Scaling = ["HIGHDPIAWARE", "DPIUNAWARE", "GDIDPISCALING"];

    static bool Chooses(object? flags) => (flags as string ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(f => Scaling.Contains(f, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Appends <c>HIGHDPIAWARE</c> to the flags of <paramref name="exe"/> (<c>~ HIGHDPIAWARE</c> when it has none), keeping the text already there. A scaling choice of the player's (<c>HIGHDPIAWARE</c>, <c>DPIUNAWARE</c>, <c>GDIDPISCALING</c>),
    /// in HKCU or, read only, in HKLM, is left alone. Null when done or not needed, else the error of a key that could not be written (the picture stays as it was).
    /// The flag is never removed (not on a Fullscreen start, not on the uninstall): it is a setting of the game's exe, and can only help a later windowed start.
    /// </summary>
    /// <param name="user">HKCU in the launcher; a temporary key in the tests.</param>
    /// <param name="machine">HKLM in the launcher (read only); a temporary key in the tests.</param>
    public static string? Set(RegistryKey user, RegistryKey machine, string exe)
    {
        try
        {
            using (var m = machine.OpenSubKey(Path)) if (Chooses(m?.GetValue(exe))) return null;
            using var k = user.CreateSubKey(Path);
            var had = k.GetValue(exe) as string;
            if (Chooses(had)) return null;
            k.SetValue(exe, string.IsNullOrWhiteSpace(had) ? "~ HIGHDPIAWARE" : had.TrimEnd() + " HIGHDPIAWARE");
            return null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return e.Message; }
    }

    static readonly string[] Unaware = ["DPIUNAWARE", "GDIDPISCALING"];

    /// <summary>
    /// Whether Windows will treat <paramref name="exe"/> as DPI-aware: <c>HIGHDPIAWARE</c> is in its flags (HKCU or HKLM) and neither <c>DPIUNAWARE</c> nor <c>GDIDPISCALING</c> is (a choice of the player's that <see cref="Set"/> leaves alone).
    /// A key that cannot be read, or no flag at all (a write that failed), is false.
    /// </summary>
    public static bool Aware(RegistryKey user, RegistryKey machine, string exe)
    {
        try
        {
            var all = new[] { machine, user }.SelectMany(root =>
            {
                using var k = root.OpenSubKey(Path);
                return (k?.GetValue(exe) as string ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            }).ToList();
            return all.Contains("HIGHDPIAWARE", StringComparer.OrdinalIgnoreCase) && !all.Any(f => Unaware.Contains(f, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }
}
