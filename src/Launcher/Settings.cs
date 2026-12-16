using System.Text.Json;

namespace Resurgence.Launcher;

/// <summary>
/// settings.json next to the exe: steam_app_id and client_exe (path of the game client relative to its install folder), and for Game settings
/// graphics_file and options_file (names relative to %APPDATA%).
/// A missing file, a missing key or a placeholder (&lt;...&gt;) gives null: the feature that needs it says "not configured", the launcher still starts.
/// server_url: the community server's address (its website gives the pictures and its services the data). game_web_host: the host name the game has built in (lowercase), which a direct start replaces (<see cref="HostName"/>).
/// profile: <c>staging</c> for a staging launcher (<see cref="LauncherProfile"/>); any other value or none is the real launcher.
/// content_key: the public key (base64 of a SubjectPublicKeyInfo, ECDSA P-256) the content list is signed with (<see cref="ContentPackages"/>); without it the launcher downloads no content.
/// </summary>
public sealed record Settings(string? SteamAppId, string? ClientExe, string? GraphicsFile = null, string? OptionsFile = null, Uri? ServerUrl = null, string? GameWebHost = null, bool Staging = false, string? ContentKey = null)
{
    // dotnet run has dotnet.exe as process: fall back to the base directory
    public static string FilePath => Path.Combine(Environment.ProcessPath is { } p && !Path.GetFileNameWithoutExtension(p).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        ? Path.GetDirectoryName(p)! : AppContext.BaseDirectory, "settings.json");

    /// <summary>
    /// The graphics file of a start without <c>/steam</c>: <c>graphics_file</c> with "_steam" taken out of its name (<c>&lt;product&gt;Settings_steam_live.cfg</c> becomes <c>&lt;product&gt;Settings_live.cfg</c>);
    /// null when the name has no "_steam" (one file for both modes).
    /// </summary>
    public string? GraphicsFileNoSteam => GraphicsFile is { } f && Path.GetFileName(f) is var name && name.Contains("_steam", StringComparison.Ordinal)
        ? Path.Combine(Path.GetDirectoryName(f)!, name.Replace("_steam", "", StringComparison.Ordinal)) : null;

    /// <summary>The graphics files (names relative to %APPDATA%) the game may start with, the one of <c>/steam</c> first: only the no-Steam one when <paramref name="plannedMode"/> (<see cref="SteamProbes.PlannedMode"/>) is "nosteam", else both.</summary>
    public IEnumerable<string> StartGraphicsFiles(string? plannedMode)
    {
        if (GraphicsFile is not { } steam) return [];
        var noSteam = GraphicsFileNoSteam;
        return (plannedMode switch { "nosteam" => new[] { noSteam ?? steam }, _ => [steam, noSteam] }).OfType<string>();
    }

    public bool Configured => SteamAppId is not null && ClientExe is not null;

    public static Settings Load(string? path = null)
    {
        Dictionary<string, string> d;
        try { d = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path ?? FilePath)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { d = []; }
        string? Get(string k) => d.TryGetValue(k, out var v) && v is { Length: > 0 } && !v.Contains('<') ? v : null;
        // all of these end up in file paths: no ids with letters, no absolute or parent-relative paths
        string? Relative(string k) => Get(k) is { } v && !Path.IsPathRooted(v) && !v.Split('\\', '/').Contains("..") ? v : null;
        // http only on this PC: the launcher's page is https, a remote http picture would be blocked as mixed content
        Uri? Server() => Get("server_url") is { } v && Uri.TryCreate(v, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http" && u.IsLoopback) ? u : null;
        var id = Get("steam_app_id");
        return new(id is not null && id.All(char.IsAsciiDigit) ? id : null, Relative("client_exe"), Relative("graphics_file"), Relative("options_file"), Server(), Get("game_web_host")?.ToLowerInvariant(), Get("profile") == "staging", Get("content_key"));
    }
}
