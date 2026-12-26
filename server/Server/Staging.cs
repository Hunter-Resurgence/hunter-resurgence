// The guard of a staging server (docs/server.md#staging): a copy of the live data that must never act on the real world or hold a production secret, and that stops serving when the copy has expired.
// `SERVER_STAGING=1` makes the settings file prove it is a staging one; a staging file may not hold the keys that reach Cloudflare, Discord, GitHub, Sentry or Steam.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Resurgence.Server;

public static class Staging
{
    public const string Variable = "SERVER_STAGING";
    public const string ExpiryFile = "expires-at";

    /// <summary>The settings a staging server never holds: each reaches a service of the real world or is a production secret.</summary>
    static readonly string[] Refused =
    [
        "cloudflare_api_token", "cloudflare_zone_id", "discord_role_bot_token", "discord_client_id", "discord_client_secret",
        "review_webhook", "news_webhook", "signup_webhook", "trophy_feed", "sentry_dsn", "steam_web_api_key", "steam_app_id",
        "bug_bounty",  // the block holds the production GitHub webhook secret
        "photo_store",  // the block holds the keys of the production bucket: a staging account deletion would delete real pictures
        "backup_store",  // the block holds the key of the production backup bucket: staging could read every player's data from it
    ];

    /// <summary>Whether the guard is on: the variable is `1`. Unset or empty: off. Anything else (`true`, `yes`, `0`) is refused, so a mistyped value never turns the guard off silently.</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable(Variable) switch
    {
        null or "" => false,
        "1" => true,
        var other => throw new InvalidDataException($"staging: {Variable} must be 1 (or unset), not \"{other}\""),
    };

    /// <summary>Checks a settings file's object: with `SERVER_STAGING=1` it must say `"staging": true`, and one that does may hold none of the refused keys and needs `offline_mode: false`.
    /// InvalidDataException names the key and says "staging".</summary>
    public static void Check(JsonObject root)
    {
        var enabled = Enabled;  // refuses a wrong value of the variable whatever the file says
        var staging = root["staging"] switch
        {
            null => false,
            JsonValue v when v.TryGetValue<bool>(out var on) => on,
            _ => throw new InvalidDataException("staging: true or false"),
        };
        if (!staging)
        {
            if (enabled) throw new InvalidDataException($"staging: {Variable}=1 is set, but the settings file lacks \"staging\": true");
            return;
        }
        foreach (var key in Refused)
            if (root[key] is { } node && !(node is JsonValue v && v.TryGetValue<string>(out var text) && text.Length == 0))  // an empty text is unset, as everywhere else
                throw new InvalidDataException($"staging: {key} is set; a staging server never holds it");
        if (root["offline_mode"] is not JsonValue off || !off.TryGetValue<bool>(out var offline) || offline)
            throw new InvalidDataException("staging: offline_mode must be false");
    }

    /// <summary>Whether the copy's `expires-at` stamp (one line, UTC, `YYYY-MM-DDTHH:MM:SSZ`, in the data folder) is in the future; InvalidDataException says why not.
    /// Checked at the start of `serve` only: the wipe job, not the server, stops a running copy. Admin commands do not check it, so a stopped copy can still be looked at.</summary>
    public static void CheckNotExpired(string dataDir, DateTimeOffset now)
    {
        var file = Path.Combine(dataDir, ExpiryFile);
        string text;
        try { text = File.ReadAllText(file).Trim(); }
        catch (FileNotFoundException) { throw new InvalidDataException($"staging: {file} is missing; this copy is not served"); }
        catch (DirectoryNotFoundException) { throw new InvalidDataException($"staging: {file} is missing; this copy is not served"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"staging: {file} is unreadable ({e.Message}); this copy is not served");
        }
        if (!DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires))
            throw new InvalidDataException($"staging: {file} is not a UTC time such as 2026-12-21T05:00:00Z; this copy is not served");
        if (expires <= now)
            throw new InvalidDataException($"staging: this copy expired at {text}; reset it before serving");
    }
}
