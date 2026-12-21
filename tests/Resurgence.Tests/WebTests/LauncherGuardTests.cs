using Resurgence.Ui;

namespace Resurgence.Tests.WebTests;

public class LauncherGuardTests
{
    [Theory]
    [InlineData("dashboard", true)]
    [InlineData("/launch-map/1?x=1", true)]
    [InlineData("Servers/", true)]
    [InlineData("tutorials#a", true)]
    [InlineData("dashboardx", false)]
    [InlineData("feed", false)]
    [InlineData("", false)]
    public void BlocksTheLauncherOnlyRoutes(string path, bool blocked) => Assert.Equal(blocked, LauncherGuard.Blocks(path));

    [Theory]
    [InlineData("wallet/ems", true)]
    [InlineData("/Messages", true)]
    [InlineData("new-message", true)]
    [InlineData("bank/ems", true)]
    [InlineData("walletx", false)]
    [InlineData("store", true)]                      // players' data, the store and the competitions are for signed-in players
    [InlineData("store/item/7", true)]
    [InlineData("profile/x", true)]
    [InlineData("profile/x/score/5", true)]
    [InlineData("competitions/details/3", true)]
    [InlineData("missions/daily", true)]
    [InlineData("servers", true)]
    [InlineData("inventory", true)]
    [InlineData("/Inventory?x=1", true)]
    [InlineData("inventoryx", false)]
    [InlineData("referral", true)]                   // the player's own page; /join/<code> is the page's to send to the sign-in, with the code kept
    [InlineData("join/K7M2QX9P", false)]
    [InlineData("rewards", true)]                    // the Rewards page, the menu entry's: signed in only
    [InlineData("/Rewards?x=1", true)]
    [InlineData("rewardsx", false)]
    [InlineData("competitions", true)]               // hidden from a signed-out visitor with its menu entry
    [InlineData("/Competitions/upcoming?x=1", true)]
    [InlineData("competitionsx", false)]
    [InlineData("leaderboards", true)]               // the menu hides them from a signed-out visitor, so a direct address shows the sign-in prompt
    [InlineData("/Leaderboards/hunterscore?page=2", true)]
    [InlineData("help/day-mission", true)]
    [InlineData("leaderboardsx", false)]
    [InlineData("help", false)]                      // the help's other tabs stay public
    [InlineData("help/guides", false)]
    [InlineData("help/day-missions", false)]
    [InlineData("feed", false)]
    [InlineData("download", false)]
    [InlineData("help/support", false)]
    [InlineData("your-data", false)]
    [InlineData("terms", false)]
    [InlineData("signin/handle", false)]
    public void NeedsASessionForTheSignedInRoutes(string path, bool needs) => Assert.Equal(needs, LauncherGuard.NeedsSession(path));

    [Theory]
    [InlineData("community_league", true)]
    [InlineData("community_league/details/3", true)]
    [InlineData("steam_callback/abc", true)]
    [InlineData("wallet/ems", false)]                // the server's: the owner's history
    [InlineData("/Messages", false)]                 // the server's: the messages between friends and the restored ones
    [InlineData("new-message", false)]
    [InlineData("bank/ems", true)]
    [InlineData("inventory", false)]                 // the server's: the owner's items, and the sale of those it buys back
    [InlineData("referral", false)]                  // the server's: the owner's code, recruits and levels
    [InlineData("rewards", false)]
    [InlineData("missions", false)]                  // the server's: the owner's missions
    [InlineData("/Missions/group/3", false)]
    [InlineData("missions/daily", false)]            // the server's: the owner's streak
    [InlineData("competitions", false)]              // the server's
    [InlineData("competitions/details/1000001/leaderboard/2", false)]
    [InlineData("community-league/3", true)]         // the league has no server side
    [InlineData("restore", false)]
    [InlineData("store", false)]
    [InlineData("profile/x", false)]
    [InlineData("leaderboards", false)]
    [InlineData("help/day-mission", false)]          // the server's, as the daily missions
    public void TheMockOnlyRoutesAreTheSignedInOnesExceptTheServersAndTheCompetitions(string path, bool mock) => Assert.Equal(mock, LauncherGuard.MockOnly(path));
}
