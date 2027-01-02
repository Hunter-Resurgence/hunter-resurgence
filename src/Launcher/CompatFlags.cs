using Microsoft.Win32;

namespace Resurgence.Launcher;

/// <summary>
/// The compatibility settings of the game's program file that can stop a start (docs/launcher.md#the-install-check): "Run this program as an administrator" and the Windows compatibility modes, as Windows keeps them in
/// <c>...\AppCompatFlags\Layers</c> under the exe's full path, per user and for all users. Only read here (<see cref="DpiCompat"/> writes its one flag to the same value). Harmless settings (high DPI, full-screen optimisations) and Windows' marks (<c>~</c>, <c>$</c>) are left out.
/// </summary>
public static class CompatFlags
{
    internal const string Layers = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";

    static readonly string[] Harmful = ["RUNASADMIN", "WIN95", "WIN98", "NT4SP5", "WIN2000", "WINXPSP2", "WINXPSP3", "WINSRV03SP1", "WINSRV08SP1", "VISTARTM", "VISTASP1", "VISTASP2", "WIN7RTM", "WIN8RTM"];

    /// <summary>The settings that can stop a start among the registry values <paramref name="values"/>, each once.</summary>
    public static IReadOnlyList<string> Harm(IEnumerable<string> values)
    {
        var set = values.SelectMany(Split).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. Harmful.Where(set.Contains)];
    }

    /// <summary>The flags of one registry value; none for null or a value that is not text.</summary>
    internal static string[] Split(object? value) => (value as string ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The value for <paramref name="exe"/> below <paramref name="root"/>, null when there is none. Throws what the registry throws.</summary>
    internal static string? Value(RegistryKey root, string exe)
    {
        using var key = root.OpenSubKey(Layers);
        return key?.GetValue(exe) as string;
    }

    /// <summary>What the registry holds for <paramref name="exe"/>: the user's value and the ones for all users (the 64-bit and the 32-bit view). A key that cannot be read gives nothing.</summary>
    public static IReadOnlyList<string> Read(string exe)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var machine32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        return Read(Registry.CurrentUser, machine, machine32, exe);
    }

    /// <param name="roots">HKCU and HKLM's two views in the launcher; temporary keys in the tests.</param>
    internal static IReadOnlyList<string> Read(RegistryKey user, RegistryKey machine, RegistryKey machine32, string exe)
    {
        var values = new List<string>();
        foreach (var root in (RegistryKey[])[user, machine, machine32])
        {
            try
            {
                if (Value(root, exe) is { } value) values.Add(value);
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return values;
    }
}
