namespace Resurgence.Services;

/// <param name="UserId">The account's number on the server, which a rename keeps; 0 where there is no server.</param>
/// <param name="Membership">The player has a membership: the single player page then leaves out its introduction.</param>
/// <param name="Avatar">The slot or link of the player's picture (<see cref="Avatars.Slot"/>).</param>
/// <param name="DiscordLinked">Whether the hunter has linked a Discord account (Linked Roles): the pages offer the link only for false; null is a server without Linked Roles.</param>
/// <param name="Imperial">The player chose imperial units (yards, pounds): the pages show them as the game does (<see cref="IAccountService.SetImperialAsync"/>).</param>
/// <param name="TimeZone">The time zone the player chose for the times of the pages (a tz database name, <see cref="IAccountService.SetTimeZoneAsync"/>); null follows the browser's.</param>
/// <param name="DateFormat">How the pages write a date (<see cref="IAccountService.SetDateFormatAsync"/>, one of <see cref="DisplayFormats.Dates"/>); null is the default.</param>
/// <param name="TimeFormat">How the pages write a time (<see cref="IAccountService.SetTimeFormatAsync"/>, one of <see cref="DisplayFormats.Times"/>); null is the default.</param>
/// <param name="SteamLicence">Whether the player's Steam account owns the game, as the server's licence check says: <c>owned</c>, <c>not_owned</c> or <c>unknown</c> (also null: an older server). The launcher says it next to its "Install with Steam" button.</param>
/// <param name="DiscordVeteranAt">The HunterScore of the Discord server's "Veteran" role (the server's `discord_veteran_at`); null is a server without Linked Roles.</param>
public sealed record Session(string Handle, int HunterScore, bool Membership = false, string Avatar = Avatars.Default, bool Imperial = false, bool? DiscordLinked = null, int? DiscordVeteranAt = null, string? SteamLicence = null, string? TimeZone = null, string? DateFormat = null, string? TimeFormat = null, long UserId = 0);

/// <summary>Where the launcher goes at start: on to the game, to the username step of a new account, or to the sign-in.</summary>
public enum StartOutcome { LoggedIn, NeedsSignup, LoggedOut, Unreachable }

/// <summary>Whether the last read of the session was answered. <see cref="Down"/>: no answer, a timeout, an error page or a reply that cannot be read. <see cref="Cut"/>: the same, and the player's network looks to be cutting the connection.</summary>
public enum ServerReach { Answers, Down, Cut }

/// <summary>Sign-in is "Sign in with Steam" (the server identifies players by their Steam id). A session whose Handle is empty is an account that has not picked its username yet.</summary>
public interface ISessionService
{
    Task<Session?> CurrentAsync();
    /// <summary>Raised after a sign-in or sign-out so the shell can switch between the public and the signed-in bar.</summary>
    event Action? Changed;
    /// <summary>Set when signing in is a page load of the community server (the website with SERVER_URL): where to go, to come back to the local path <paramref name="next"/>. Null: sign in with <see cref="SignInWithBrowserAsync"/> (the launcher, the development mock).</summary>
    string? SignInUrl(string next) => null;
    /// <summary>Where a player links Discord (the community server's <c>/discord/link</c>): a path of the website, or the whole address when the launcher opens it in the browser. Null: nothing to offer.</summary>
    string? DiscordLinkUrl => null;
    /// <summary>Signs in with Steam through the player's browser and ends when the player has signed in there (a session now exists), cancelled, or ran out of time. A cancel is <c>new Result(false)</c>: no message.</summary>
    Task<Result> SignInWithBrowserAsync() => Task.FromResult(Result.Fail("Signin.LinkFailed"));
    /// <summary>The whole address the running <see cref="SignInWithBrowserAsync"/> asked the browser to open, which the player can paste into a browser by hand (it is the same sign-in, so the loopback listener completes it); null when none waits.</summary>
    string? BrowserSignInUrl => null;
    /// <summary>The running <see cref="SignInWithBrowserAsync"/> could not open the browser: the page says so and offers <see cref="BrowserSignInUrl"/> at once.</summary>
    bool BrowserOpenFailed => false;
    /// <summary>Ends a <see cref="SignInWithBrowserAsync"/> that still waits (the player cancelled or left the sign-in).</summary>
    void CancelBrowserSignIn() { }
    Task<Result> SetHandleAsync(string handle);
    /// <summary>Not <see cref="ServerReach.Answers"/>: nobody knows whether the session still holds, so the player is not signed out (the launcher; the website and the mocks always answer).</summary>
    ServerReach Reach => ServerReach.Answers;
    event Action? ReachChanged { add { } remove { } }
    Task<StartOutcome> StartAsync();
    Task SignOutAsync();
    /// <summary>Accounts older than the current agreements have to accept them once before the feed shows; false until they have.</summary>
    Task<bool> LicenseAcceptedAsync();
    Task AcceptLicenseAsync();
}
