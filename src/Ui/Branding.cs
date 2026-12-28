using System.Text.Json;

namespace Resurgence.Ui;

/// <summary>
/// The project's external links, read from the untracked settings.json (link_support, ...).
/// A missing file, a missing key or a placeholder (&lt;...&gt;) gives no link, so the repository never needs the real values.
/// </summary>
public sealed class Branding
{
    readonly Dictionary<string, string> values;

    public Branding(Dictionary<string, string>? values = null) => this.values = values ?? [];

    public static Branding Load(string path)
    {
        try { return new(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    string? Get(string key) => values.TryGetValue(key, out var v) && v.Length > 0 && !v.Contains('<') ? v : null;

    /// <summary>External link by short key (news, support, ...); null when not configured.</summary>
    public string? Link(string key) => Get("link_" + key);

    /// <summary>The release tag the Download page links the Setup (v0.60.2) or the small installer (installer-1.0.0) of (setup_release, from SETUP_RELEASE); null: the latest release's Setup.
    /// Pinned because SmartScreen builds a file's reputation from its downloads (#1609); whether the signature's publisher reputation alone is enough is not known.</summary>
    public string? SetupRelease => Get("setup_release");

    /// <summary>The Download page gives out the small installer (native/installer), which downloads the newest Setup itself.</summary>
    public bool SmallInstaller => SetupRelease?.StartsWith("installer-", StringComparison.Ordinal) == true;

    /// <summary>This branding with <paramref name="key"/> (link_backup, ...) set to <paramref name="value"/>, which wins over settings.json; an empty or missing value keeps the current one.</summary>
    public Branding With(string key, string? value) => string.IsNullOrEmpty(value) ? this : new(new Dictionary<string, string>(values) { [key] = value });
}
