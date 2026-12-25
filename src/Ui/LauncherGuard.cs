namespace Resurgence.Ui;

/// <summary>Routes the website does not serve: those only the launcher has (back to the feed), and those that need a signed-in player
/// (the sign-in prompt in their place while signed out, in the launcher too).</summary>
public static class LauncherGuard
{
    // the multiplayer pages exist only in the launcher because a game is played from the player's own PC
    static readonly string[] LauncherOnly = ["dashboard", "launch-map", "servers", "tutorials"];
    // signed-in players only: the old "V" routes (the inventory lists missions, wallet, messages, settings, dashboard, welcome and more), the inventory, players' data, the store, the
    // open games (the launcher's servers page) and the competitions (the server refuses their reads signed out: docs/website.md#signed-in-players-only)
    static readonly string[] SignedIn = ["missions", "wallet", "bank", "messages", "new-message", "settings", "invite-friends", "welcome", "community-league", "community_league", "steam_callback", "restore",
        "store", "profile", "competitions", "servers", "inventory", "referral", "rewards",
        // public before #1294, now hidden from a signed-out visitor with the menu entries (the website and the launcher show only the news, the download and the help's support tab)
        "leaderboards", "help/day-mission"];
    // the routes whose data is still the mock's: the website with a community server does not serve them (HostMode.Live). The competitions are the server's (the community league's
    // are not, and stay hidden: docs/launcher.md#competitions). The wallet, the messages and the missions (the daily ones too) are the server's
    // (the wallet's bank tab is the page's to hide); so is the new message page (messages between friends). The settings page is the server's for the avatar, the name, the header picture and the multiplayer bans, its four working items; the store, the inventory, the profiles, the games and the referral and rewards pages are the server's
    // no bank, as it would take real money; the rest has no data on the server
    static readonly string[] MockData = [.. SignedIn.Except(["restore", "wallet", "messages", "new-message", "missions", "settings", "store", "profile", "servers", "inventory", "referral", "rewards", "leaderboards", "help/day-mission", "competitions"])];

    public static bool Blocks(string path) => Starts(path, LauncherOnly);

    public static bool NeedsSession(string path) => Starts(path, SignedIn);

    public static bool MockOnly(string path) => Starts(path, MockData);

    /// <summary>Where the launcher's sign-in returns to (<c>?next=</c> of its pages): a local path of the app (one leading "/", visible ASCII, no backslash), never another site and never a sign-in page itself; null otherwise (the start's own choice).</summary>
    public static string? Destination(string? next) =>
        // an allow-list: one leading "/" then visible ASCII only, so no control character (a browser drops a tab or a newline, "/<tab>/host" would become "//host") and no backslash (read as "/") anywhere
        next is { Length: > 0 } && next[0] == '/' && (next.Length == 1 || next[1] != '/') && next.All(c => c is > ' ' and < (char)127 && c != '\\') && !Starts(next, ["splash", "signup"]) ? next : null;

    /// <summary><paramref name="path"/> with the sign-in's destination <paramref name="next"/> carried along, when it is one (<see cref="Destination"/>).</summary>
    public static string WithNext(string path, string? next) => Destination(next) is { } d ? path + "?next=" + Uri.EscapeDataString(d) : path;

    static bool Starts(string path, string[] prefixes)
    {
        path = path.Split('?', '#')[0].Trim('/');
        return prefixes.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase) || path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase));
    }
}
